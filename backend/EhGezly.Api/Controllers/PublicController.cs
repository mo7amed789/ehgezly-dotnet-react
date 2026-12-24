using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EhGezly.Api.Controllers;

[ApiController]
[Route("api/public")]
[AllowAnonymous]
public class PublicController(AppDbContext db, IConfiguration? configuration = null, TimeProvider? clock = null) : ControllerBase
{
    private bool OnlinePaymentsEnabled => configuration?.GetValue<bool?>("Payments:OnlineEnabled") ??
        (HttpContext?.RequestServices?.GetService<IHostEnvironment>()?.IsDevelopment() ?? false); // B-42 fail closed

    [HttpGet("capabilities")]
    public IActionResult Capabilities() => Ok(new
    {
        onlinePaymentsEnabled = OnlinePaymentsEnabled
    });

    [HttpGet("specializations")]
    public async Task<IActionResult> Specializations()
    {
        var (skip, take) = Pagination.From(HttpContext);
        var q = db.Specializations.AsNoTracking().Where(s => s.IsActive);
        Pagination.SetTotal(HttpContext, await q.CountAsync());
        return Ok(await q.OrderBy(s => s.Name).Skip(skip).Take(take)
            .Select(s => new { id = s.SpecializationID, name = s.Name }).ToListAsync());
    }

    [HttpGet("clinics")]
    public async Task<IActionResult> Clinics()
    {
        var (skip, take) = Pagination.From(HttpContext);
        var q = db.Clinics.AsNoTracking().Where(c => c.IsActive);
        Pagination.SetTotal(HttpContext, await q.CountAsync());
        var clinics = await q.OrderBy(c => c.Name).Skip(skip).Take(take).ToListAsync();
        var clinicIds = clinics.Select(c => c.ClinicID).ToList();
        var photos = (await db.ClinicPhotos.AsNoTracking()
                .Where(p => clinicIds.Contains(p.ClinicID))
                .OrderBy(p => p.SortOrder).ThenBy(p => p.ClinicPhotoID).ToListAsync())
            .GroupBy(p => p.ClinicID)
            .ToDictionary(g => g.Key, g => g.Select(ClinicPhotos.Payload).ToList());
        return Ok(clinics.Select(c => new
        {
            id = c.ClinicID, name = c.Name, address = c.Address, phone = c.Phone,
            latitude = c.Latitude, longitude = c.Longitude,
            photos = photos.GetValueOrDefault(c.ClinicID) ?? new List<object>()
        }));
    }

    /// Doctor directory: one card per doctor-clinic assignment (price/duration live there).
    [HttpGet("doctors")]
    public async Task<IActionResult> Doctors(
        [FromQuery] string? search, [FromQuery] int? specializationId, [FromQuery] int? clinicId)
    {
        var q = db.DoctorClinics
            .Include(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(dc => dc.Doctor).ThenInclude(d => d.Specialization)
            .Include(dc => dc.Clinic)
            .Where(dc => dc.IsActive && dc.Doctor.IsActive && dc.Doctor.User.IsActive && dc.Clinic.IsActive);
        if (specializationId.HasValue)
            q = q.Where(dc => dc.Doctor.SpecializationID == specializationId.Value);
        if (clinicId.HasValue)
            q = q.Where(dc => dc.ClinicID == clinicId.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim()[..Math.Min(100, search.Trim().Length)];
            q = q.Where(dc => dc.Doctor.User.FullName.Contains(term)
                           || dc.Doctor.Specialization.Name.Contains(term)
                           || dc.Clinic.Name.Contains(term)
                           || dc.Clinic.Address.Contains(term));
        }
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await q.CountAsync());
        var assignments = await q.AsNoTracking().OrderBy(dc => dc.DoctorID).ThenBy(dc => dc.ClinicID)
            .Skip(skip).Take(take).ToListAsync();
        var pageDoctorIds = assignments.Select(a => a.DoctorID).Distinct().ToList();
        var ratings = await db.Reviews.AsNoTracking()
            .Where(r => r.IsVisible && pageDoctorIds.Contains(r.Appointment.DoctorID))
            .GroupBy(r => r.Appointment.DoctorID)
            .Select(g => new { DoctorID = g.Key, Avg = g.Average(r => (double)r.Rating), Count = g.Count() })
            .ToDictionaryAsync(x => x.DoctorID);

        var nextAvailable = await NextAvailable.ComputeAsync(db,
            assignments.Select(dc => new NextAvailable.Assignment(
                dc.DoctorID, dc.ClinicID, dc.ConsultationDurationMinutes, dc.MaxPatientsPerDay)).ToList(),
            clock);
        return Ok(assignments.Select(dc =>
        {
            var next = nextAvailable.GetValueOrDefault((dc.DoctorID, dc.ClinicID));
            return new
            {
                doctorId = dc.DoctorID,
                doctorName = dc.Doctor.User.FullName,
                specializationId = dc.Doctor.SpecializationID,
                specialty = dc.Doctor.Specialization.Name,
                subtitle = dc.Doctor.Subtitle,
                photoUrl = dc.Doctor.PhotoUrl,
                clinicId = dc.ClinicID,
                clinicName = dc.Clinic.Name,
                clinicAddress = dc.Clinic.Address,
                latitude = dc.Clinic.Latitude,
                longitude = dc.Clinic.Longitude,
                price = dc.ConsultationPrice,
                durationMinutes = dc.ConsultationDurationMinutes,
                rating = ratings.TryGetValue(dc.DoctorID, out var r) ? Math.Round(r.Avg, 1) : (double?)null,
                reviewCount = ratings.TryGetValue(dc.DoctorID, out var r2) ? r2.Count : 0,
                nextAvailableAt = NextAvailable.Iso(next),
                nextAvailableClinicId = next is null ? (int?)null : dc.ClinicID
            };
        }));
    }

    /// <summary>Doctor public profile: bio, clinics with fees, rating summary and visible reviews.</summary>
    [HttpGet("doctors/{id:int}")]
    public async Task<IActionResult> DoctorProfile(int id)
    {
        var doctor = await db.Doctors
            .Include(d => d.User).Include(d => d.Specialization)
            .Include(d => d.DoctorClinics).ThenInclude(dc => dc.Clinic)
            .FirstOrDefaultAsync(d => d.DoctorID == id && d.IsActive && d.User.IsActive);
        if (doctor is null) return NotFound(new { error = "الطبيب غير موجود" });

        // B-23: aggregate + breakdown in SQL; only the latest 20 reviews load.
        var reviewStats = await db.Reviews.AsNoTracking()
            .Where(r => r.Appointment.DoctorID == id && r.IsVisible)
            .GroupBy(r => (int)r.Rating)
            .Select(g => new { Stars = g.Key, Count = g.Count() }).ToListAsync();
        var reviewCount = reviewStats.Sum(x => x.Count);
        var reviews = await db.Reviews.AsNoTracking()
            .Where(r => r.Appointment.DoctorID == id && r.IsVisible)
            .OrderByDescending(r => r.CreatedAt)
            .Take(20)
            .Select(r => new
            {
                rating = (int)r.Rating, r.Comment, r.CreatedAt,
                patientName = r.Appointment.Patient.FullName
            }).ToListAsync();

        static string Mask(string name)
        {
            var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "مريض";
            return parts.Length == 1 ? parts[0] : $"{parts[0]} {parts[1][0]}.";
        }

        var activeClinics = doctor.DoctorClinics
            .Where(dc => dc.IsActive && dc.Clinic.IsActive).OrderBy(dc => dc.ClinicID).ToList();
        var nextByClinic = await NextAvailable.ComputeAsync(db,
            activeClinics.Select(dc => new NextAvailable.Assignment(
                dc.DoctorID, dc.ClinicID, dc.ConsultationDurationMinutes, dc.MaxPatientsPerDay)).ToList(),
            clock);
        var earliest = activeClinics
            .Select(dc => (dc.ClinicID, Next: nextByClinic.GetValueOrDefault((dc.DoctorID, dc.ClinicID))))
            .Where(x => x.Next is not null).OrderBy(x => x.Next).FirstOrDefault();
        var profileClinicIds = activeClinics.Select(dc => dc.ClinicID).ToList();
        var clinicPhotos = (await db.ClinicPhotos.AsNoTracking()
                .Where(p => profileClinicIds.Contains(p.ClinicID))
                .OrderBy(p => p.SortOrder).ThenBy(p => p.ClinicPhotoID).ToListAsync())
            .GroupBy(p => p.ClinicID)
            .ToDictionary(g => g.Key, g => g.Select(ClinicPhotos.Payload).ToList());

        return Ok(new
        {
            doctorId = doctor.DoctorID,
            doctorName = doctor.User.FullName,
            specializationId = doctor.SpecializationID,
            specialty = doctor.Specialization.Name,
            subtitle = doctor.Subtitle,
            achievement = doctor.Achievement,
            practiceStartDate = doctor.PracticeStartDate?.ToString("yyyy-MM-dd"),
            photoUrl = doctor.PhotoUrl,
            rating = reviewCount > 0
                ? Math.Round(reviewStats.Sum(x => (double)x.Stars * x.Count) / reviewCount, 1) : (double?)null,
            reviewCount,
            ratingBreakdown = Enumerable.Range(1, 5).Reverse().Select(star => new
            {
                stars = star,
                count = reviewStats.FirstOrDefault(x => x.Stars == star)?.Count ?? 0
            }),
            nextAvailableAt = NextAvailable.Iso(earliest.Next),
            nextAvailableClinicId = earliest.Next is null ? (int?)null : earliest.ClinicID,
            clinics = activeClinics.Select(dc =>
            {
                var next = nextByClinic.GetValueOrDefault((dc.DoctorID, dc.ClinicID));
                return new
                {
                    clinicId = dc.ClinicID,
                    clinicName = dc.Clinic.Name,
                    clinicAddress = dc.Clinic.Address,
                    clinicPhone = dc.Clinic.Phone,
                    latitude = dc.Clinic.Latitude,
                    longitude = dc.Clinic.Longitude,
                    photos = clinicPhotos.GetValueOrDefault(dc.ClinicID) ?? new List<object>(),
                    price = dc.ConsultationPrice,
                    durationMinutes = dc.ConsultationDurationMinutes,
                    nextAvailableAt = NextAvailable.Iso(next),
                    nextAvailableClinicId = next is null ? (int?)null : dc.ClinicID
                };
            }),
            reviews = reviews.Select(r => new
            {
                rating = r.rating,
                comment = r.Comment,
                createdAt = r.CreatedAt,
                patientName = Mask(r.patientName)
            })
        });
    }

    /// <summary>Clinic public profile: contact info, doctors working there and their weekly hours.</summary>
    [HttpGet("clinics/{id:int}")]
    public async Task<IActionResult> ClinicProfile(int id)
    {
        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.ClinicID == id && c.IsActive);
        if (clinic is null) return NotFound(new { error = "العيادة غير موجودة" });

        var assignments = await db.DoctorClinics
            .Include(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(dc => dc.Doctor).ThenInclude(d => d.Specialization)
            .Where(dc => dc.ClinicID == id && dc.IsActive && dc.Doctor.IsActive && dc.Doctor.User.IsActive)
            .OrderBy(dc => dc.DoctorID).ToListAsync();

        var doctorIds = assignments.Select(a => a.DoctorID).ToList();
        var ratings = (await db.Reviews
                .Where(r => r.IsVisible && doctorIds.Contains(r.Appointment.DoctorID))
                .GroupBy(r => r.Appointment.DoctorID)
                .Select(g => new { DoctorID = g.Key, Avg = g.Average(r => (double)r.Rating), Count = g.Count() })
                .ToListAsync())
            .ToDictionary(x => x.DoctorID);

        var schedules = await db.DoctorSchedules
            .Include(s => s.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
            .Where(s => s.ClinicID == id && s.IsActive
                        && s.DoctorClinic.IsActive && s.DoctorClinic.Doctor.IsActive && s.DoctorClinic.Doctor.User.IsActive && s.DoctorClinic.Clinic.IsActive)
            .OrderBy(s => s.DayOfWeek).ThenBy(s => s.StartTime)
            .ToListAsync();

        return Ok(new
        {
            clinicId = clinic.ClinicID,
            name = clinic.Name,
            address = clinic.Address,
            phone = clinic.Phone,
            email = clinic.Email,
            latitude = clinic.Latitude,
            longitude = clinic.Longitude,
            photos = await ClinicPhotos.ListAsync(db, clinic.ClinicID),
            doctors = assignments.Select(dc => new
            {
                doctorId = dc.DoctorID,
                doctorName = dc.Doctor.User.FullName,
                specializationId = dc.Doctor.SpecializationID,
                specialty = dc.Doctor.Specialization.Name,
                subtitle = dc.Doctor.Subtitle,
                photoUrl = dc.Doctor.PhotoUrl,
                clinicId = clinic.ClinicID,
                clinicName = clinic.Name,
                clinicAddress = clinic.Address,
                latitude = clinic.Latitude,
                longitude = clinic.Longitude,
                price = dc.ConsultationPrice,
                durationMinutes = dc.ConsultationDurationMinutes,
                rating = ratings.TryGetValue(dc.DoctorID, out var r) ? Math.Round(r.Avg, 1) : (double?)null,
                reviewCount = ratings.TryGetValue(dc.DoctorID, out var r2) ? r2.Count : 0
            }),
            schedules = schedules.Select(s => new
            {
                doctorId = s.DoctorID,
                doctorName = s.DoctorClinic.Doctor.User.FullName,
                dayOfWeek = (int)s.DayOfWeek,
                startTime = s.StartTime.ToString("HH:mm"),
                endTime = s.EndTime.ToString("HH:mm")
            })
        });
    }

    /// <summary>Public contact form → stored for the admin inbox.</summary>
    [HttpPost("contact")]
    [EnableRateLimiting("public-contact")]
    public async Task<IActionResult> Contact(ContactDto dto)
    {
        var message = new ContactMessage
        {
            FullName = dto.FullName.Trim(),
            Email = dto.Email.Trim().ToLowerInvariant(),
            Phone = string.IsNullOrWhiteSpace(dto.Phone) ? null : dto.Phone.Trim(),
            Subject = dto.Subject.Trim(),
            Message = dto.Message.Trim()
        };
        db.ContactMessages.Add(message);
        await db.SaveChangesAsync();
        return Ok(new { ok = true, id = message.ContactMessageID });
    }

    /// <summary>Sessions + busy slots for the next 30 days for one doctor at one clinic.</summary>
    [HttpGet("availability")]
    public async Task<IActionResult> Availability(
        [FromQuery] int doctorId, [FromQuery] int clinicId)
    {
        var assignment = await db.DoctorClinics.AsNoTracking()
            .FirstOrDefaultAsync(dc => dc.DoctorID == doctorId && dc.ClinicID == clinicId && dc.IsActive &&
                dc.Doctor.IsActive && dc.Doctor.User.IsActive && dc.Clinic.IsActive);
        if (assignment is null) return NotFound(new { error = "الطبيب غير مرتبط بهذه العيادة" });
        var policy = await db.ClinicPaymentPolicies.AsNoTracking()
            .SingleOrDefaultAsync(p => p.ClinicID == clinicId && p.IsActive);
        var requiredOnline = policy?.CollectionModel == PaymentModels.Deposit
            ? Money.Major(policy.FixedDepositMinor) : assignment.ConsultationPrice;

        var today = CairoTime.Today;
        var until = today.AddDays(30);
        var sessions = await db.DoctorSessions.AsNoTracking()
            .Where(s => s.DoctorID == doctorId && s.ClinicID == clinicId
                        && s.IsActive && s.IsBookable && s.SessionDate >= today && s.SessionDate <= until)
            .OrderBy(s => s.SessionDate).ThenBy(s => s.StartTime)
            .Take(200).ToListAsync();
        var sessionIds = sessions.Select(s => s.SessionID).ToList();
        var busy = await db.Appointments.AsNoTracking()
            .Where(a => sessionIds.Contains(a.SessionID)
                        && Lookup.Occupying.Contains(a.BookingStatusID))
            .Select(a => new { a.SessionID, a.AppointmentTime, a.DurationMinutes })
            .ToListAsync();

        return Ok(new
        {
            durationMinutes = assignment.ConsultationDurationMinutes,
            price = assignment.ConsultationPrice,
            currency = policy?.Currency ?? "EGP",
            collectionModel = policy?.CollectionModel ?? PaymentModels.Full,
            requiredOnlineAmount = requiredOnline,
            clinicBalanceAmount = Math.Max(0m, assignment.ConsultationPrice - requiredOnline),
            onlinePaymentsEnabled = OnlinePaymentsEnabled,
            today = today.ToString("yyyy-MM-dd"),
            nowMinutes = CairoTime.NowMinutes,
            sessions = sessions.Select(s =>
            {
                var slots = busy.Where(b => b.SessionID == s.SessionID).ToList();
                return new
                {
                    sessionId = s.SessionID,
                    date = s.SessionDate.ToString("yyyy-MM-dd"),
                    startMinutes = s.StartTime.Hour * 60 + s.StartTime.Minute,
                    endMinutes = s.EndTime.Hour * 60 + s.EndTime.Minute,
                    capacity = s.MaxPatients,
                    bookedCount = slots.Count,
                    busy = slots.Select(b => new
                    {
                        startMinutes = b.AppointmentTime.Hour * 60 + b.AppointmentTime.Minute,
                        durationMinutes = b.DurationMinutes
                    })
                };
            })
        });
    }
}
