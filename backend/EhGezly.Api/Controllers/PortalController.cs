using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

[ApiController]
[Authorize]
public class PortalController(AppDbContext db) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);

    // ---- Family members (patient) ----
    [HttpGet("/api/patients/mine")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> MyPatients() => Ok(await db.Patients
        .Where(p => p.OwnerUserID == Uid && p.IsActive)
        .OrderBy(p => p.PatientID)
        .Select(p => new
        {
            id = p.PatientID, fullName = p.FullName,
            relationshipType = p.RelationshipType, phone = p.Phone
        }).ToListAsync());

    [HttpPost("/api/patients/family")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> AddFamily(FamilyMemberDto dto)
    {
        if (dto.RelationshipType is not ("Son" or "Daughter"))
            return BadRequest(new { error = "حالياً يمكن إضافة الأبناء المعالين فقط" });
        var patient = new Patient
        {
            OwnerUserID = Uid, FullName = dto.FullName.Trim(),
            RelationshipType = dto.RelationshipType
        };
        db.Patients.Add(patient);
        await db.SaveChangesAsync();
        return Ok(new
        {
            id = patient.PatientID, fullName = patient.FullName,
            relationshipType = patient.RelationshipType, phone = patient.Phone
        });
    }

    // ---- Notifications ----
    [HttpGet("/api/notifications")]
    public async Task<IActionResult> Notifications(int pageSize = 100, int? beforeId = null)
    {
        if (pageSize < 1 || pageSize > 100 || beforeId <= 0)
            return BadRequest(new { error = "invalid_pagination" });
        return Ok(await db.Notifications
        .Where(n => n.UserID == Uid)
        .Where(n => beforeId == null || n.NotificationID < beforeId)
        .OrderByDescending(n => n.NotificationID).Take(pageSize)
        .Select(n => new
        {
            id = n.NotificationID, title = n.Title, body = n.Body,
            isRead = n.IsRead, createdAt = n.CreatedAt,
            relatedAppointmentId = n.RelatedAppointmentID
        }).ToListAsync());
    }

    [HttpPost("/api/notifications/read-all")]
    public async Task<IActionResult> ReadAll()
    {
        var unread = await db.Notifications
            .Where(n => n.UserID == Uid && !n.IsRead).ToListAsync();
        foreach (var n in unread) { n.IsRead = true; n.ReadAt = DateTime.UtcNow; }
        await db.SaveChangesAsync();
        return Ok(new { updated = unread.Count });
    }

    [HttpGet("/api/notifications/unread-count")]
    public async Task<IActionResult> UnreadCount() =>
        Ok(new { count = await db.Notifications.CountAsync(n => n.UserID == Uid && !n.IsRead) });

    [HttpPost("/api/notifications/{id:int}/read")]
    public async Task<IActionResult> ReadOne(int id)
    {
        var notification = await db.Notifications.FirstOrDefaultAsync(n => n.NotificationID == id && n.UserID == Uid);
        if (notification is null) return NotFound(new { error = "الإشعار غير موجود" });
        if (!notification.IsRead)
        {
            notification.IsRead = true;
            notification.ReadAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        return Ok(new { id = notification.NotificationID, isRead = true });
    }

    [HttpGet("/api/notifications/preferences")]
    public async Task<IActionResult> NotificationPreferences()
    {
        var preference = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserID == Uid);
        return Ok(new
        {
            preferredLanguage = preference?.PreferredLanguage ?? "ar",
            emailRemindersEnabled = preference?.EmailRemindersEnabled ?? true,
            emailUpdatesEnabled = preference?.EmailUpdatesEnabled ?? true
        });
    }

    [HttpPut("/api/notifications/preferences")]
    public async Task<IActionResult> UpdateNotificationPreferences(NotificationPreferenceDto dto)
    {
        var language = dto.PreferredLanguage.Trim().ToLowerInvariant();
        if (language is not ("ar" or "en")) return BadRequest(new { error = "language must be ar or en" });
        var preference = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserID == Uid);
        if (preference is null)
        {
            preference = new NotificationPreference { UserID = Uid };
            db.NotificationPreferences.Add(preference);
        }
        preference.PreferredLanguage = language;
        preference.EmailRemindersEnabled = dto.EmailRemindersEnabled;
        preference.EmailUpdatesEnabled = dto.EmailUpdatesEnabled;
        await db.SaveChangesAsync();
        return Ok(new
        {
            preferredLanguage = preference.PreferredLanguage,
            emailRemindersEnabled = preference.EmailRemindersEnabled,
            emailUpdatesEnabled = preference.EmailUpdatesEnabled
        });
    }

    // ---- Sessions (doctor: own, receptionist: assigned clinics, admin: all) ----
    [HttpGet("/api/sessions")]
    [Authorize(Roles = "Doctor,Receptionist,PlatformAdmin")]
    public async Task<IActionResult> Sessions()
    {
        var today = CairoTime.Today;
        var q = db.DoctorSessions
            .Include(s => s.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(s => s.DoctorClinic).ThenInclude(dc => dc.Clinic)
            .Where(s => s.IsActive && s.SessionDate >= today);
        if (User.IsInRole("Doctor"))
            q = q.Where(s => s.DoctorClinic.Doctor.UserID == Uid);
        else if (User.IsInRole("Receptionist"))
        {
            var clinicIds = await Mapping.ReceptionistClinicIds(db, Uid);
            q = q.Where(s => clinicIds.Contains(s.ClinicID));
        }
        var sessions = await q.OrderBy(s => s.SessionDate).ThenBy(s => s.StartTime)
            .Take(300).ToListAsync();
        var ids = sessions.Select(s => s.SessionID).ToList();
        var counts = await db.Appointments
            .Where(a => ids.Contains(a.SessionID) && Lookup.Occupying.Contains(a.BookingStatusID))
            .GroupBy(a => a.SessionID)
            .Select(g => new { SessionID = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SessionID, x => x.Count);
        return Ok(sessions.Select(s => new
        {
            sessionId = s.SessionID, doctorId = s.DoctorID, clinicId = s.ClinicID,
            doctorName = s.DoctorClinic.Doctor.User.FullName,
            clinicName = s.DoctorClinic.Clinic.Name,
            date = s.SessionDate.ToString("yyyy-MM-dd"),
            startMinutes = s.StartTime.Hour * 60 + s.StartTime.Minute,
            endMinutes = s.EndTime.Hour * 60 + s.EndTime.Minute,
            capacity = s.MaxPatients,
            bookedCount = counts.GetValueOrDefault(s.SessionID)
        }));
    }
}

[ApiController]
[Route("api/admin")]
[Authorize(Roles = "PlatformAdmin")]
public class AdminController(AppDbContext db, AuditService? audit = null) : ControllerBase
{
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);

    [HttpPost("clinics")]
    public async Task<IActionResult> AddClinic(ClinicDto dto)
    {
        var clinic = new Clinic
        {
            Name = dto.Name.Trim(), Address = dto.Address.Trim(), Phone = dto.Phone?.Trim()
        };
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Clinics.Add(clinic);
        await db.SaveChangesAsync();
        Audit.Record(AuditActions.ClinicCreated, "Clinic", clinic.ClinicID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?> { ["clinicId"] = clinic.ClinicID });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { id = clinic.ClinicID, name = clinic.Name, address = clinic.Address });
    }

    [HttpPost("specializations")]
    public async Task<IActionResult> AddSpecialization(SpecializationDto dto)
    {
        var name = dto.Name.Trim();
        if (await db.Specializations.AnyAsync(s => s.Name == name))
            return Conflict(new { error = "التخصص موجود بالفعل" });
        var spec = new Specialization { Name = name };
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Specializations.Add(spec);
        await db.SaveChangesAsync();
        Audit.Record(AuditActions.SpecializationCreated, "Specialization", spec.SpecializationID.ToString(),
            AuditOutcomes.Success);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { id = spec.SpecializationID, name = spec.Name });
    }

    [HttpPost("doctors")]
    public async Task<IActionResult> AddDoctor(DoctorDto dto)
    {
        var email = dto.Email.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(u => u.Email == email))
            return Conflict(new { error = "البريد الإلكتروني مسجل بالفعل" });
        if (await db.Users.AnyAsync(u => u.Phone == dto.Phone.Trim()))
            return Conflict(new { error = "رقم الهاتف مسجل بالفعل" });
        if (!await db.Specializations.AnyAsync(s => s.SpecializationID == dto.SpecializationID))
            return BadRequest(new { error = "تخصص غير صالح" });
        if (!await db.Clinics.AnyAsync(c => c.ClinicID == dto.ClinicID))
            return BadRequest(new { error = "عيادة غير صالحة" });

        var user = new User
        {
            FullName = dto.FullName.Trim(), Email = email, Phone = dto.Phone.Trim()
        };
        user.PasswordHash = new PasswordHasher<User>()
            .HashPassword(user, dto.Password ?? Seed.DemoPassword);
        user.UserRoles.Add(new UserRole { RoleID = Lookup.RoleDoctor });
        var doctor = new Doctor
        {
            User = user, SpecializationID = dto.SpecializationID,
            Subtitle = dto.Subtitle?.Trim()
        };
        doctor.DoctorClinics.Add(new DoctorClinic
        {
            ClinicID = dto.ClinicID, ConsultationPrice = dto.Price,
            ConsultationDurationMinutes = dto.DurationMinutes
        });
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Doctors.Add(doctor);
        await db.SaveChangesAsync();
        Audit.Record(AuditActions.DoctorCreated, "Doctor", doctor.DoctorID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctor.DoctorID,
                ["targetUserId"] = user.UserID,
                ["targetRole"] = "Doctor",
                ["clinicId"] = dto.ClinicID,
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await Seed.EnsureSessionsAsync(db);
        return Ok(new { doctorId = doctor.DoctorID, doctorName = user.FullName });
    }

    [HttpPost("assignments")]
    public async Task<IActionResult> AddAssignment(AssignmentDto dto)
    {
        if (await db.DoctorClinics.AnyAsync(dc =>
                dc.DoctorID == dto.DoctorID && dc.ClinicID == dto.ClinicID))
            return Conflict(new { error = "الطبيب مرتبط بهذه العيادة بالفعل" });
        await using var tx = await db.Database.BeginTransactionAsync();
        db.DoctorClinics.Add(new DoctorClinic
        {
            DoctorID = dto.DoctorID, ClinicID = dto.ClinicID,
            ConsultationPrice = dto.Price, ConsultationDurationMinutes = dto.DurationMinutes
        });
        await db.SaveChangesAsync();
        Audit.Record(AuditActions.AssignmentCreated, "DoctorClinic", $"{dto.DoctorID}:{dto.ClinicID}",
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = dto.DoctorID,
                ["clinicId"] = dto.ClinicID,
                ["isActive"] = true,
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await Seed.EnsureSessionsAsync(db);
        return Ok(new { ok = true });
    }

    [HttpPost("sessions")]
    public async Task<IActionResult> AddSession(SessionDto dto)
    {
        if (!DateOnly.TryParse(dto.Date, out var date)
            || !TimeOnly.TryParse(dto.StartTime, out var start)
            || !TimeOnly.TryParse(dto.EndTime, out var end))
            return BadRequest(new { error = "تاريخ أو وقت غير صالح" });
        if (date < CairoTime.Today) return BadRequest(new { error = "لا يمكن إنشاء جلسة في الماضي" });
        if (end <= start) return BadRequest(new { error = "وقت الانتهاء يجب أن يكون بعد وقت البدء" });
        var assignment = await db.DoctorClinics.FirstOrDefaultAsync(dc =>
            dc.DoctorID == dto.DoctorID && dc.ClinicID == dto.ClinicID && dc.IsActive);
        if (assignment is null)
            return BadRequest(new { error = "الطبيب غير مرتبط بهذه العيادة" });
        var overlap = await db.DoctorSessions.AnyAsync(s =>
            s.DoctorID == dto.DoctorID && s.SessionDate == date && s.IsActive
            && s.StartTime < end && s.EndTime > start);
        if (overlap)
            return Conflict(new { error = "الطبيب لديه جلسة متداخلة في هذا الوقت" });
        var capacity = dto.MaxPatients
            ?? (int)((end - start).TotalMinutes / assignment.ConsultationDurationMinutes);
        if (capacity <= 0) return BadRequest(new { error = "الجلسة قصيرة جداً" });
        var session = new DoctorSession
        {
            DoctorID = dto.DoctorID, ClinicID = dto.ClinicID, SessionDate = date,
            StartTime = start, EndTime = end, MaxPatients = capacity
        };
        await using var tx = await db.Database.BeginTransactionAsync();
        db.DoctorSessions.Add(session);
        await db.SaveChangesAsync();
        Audit.Record(AuditActions.SessionCreated, "DoctorSession", session.SessionID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["sessionId"] = session.SessionID,
                ["doctorId"] = session.DoctorID,
                ["clinicId"] = session.ClinicID,
                ["maxPatients"] = capacity,
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { sessionId = session.SessionID });
    }

    [HttpGet("reports")]
    public async Task<IActionResult> Reports()
    {
        var appointments = await db.Appointments
            .Select(a => new { a.AppointmentID, a.BookingStatusID, a.ClinicID, a.ConsultationPrice })
            .ToListAsync();
        var payments = await db.Payments
            .Select(p => new { p.AppointmentID, p.PaymentStatusID, p.PaidAt, p.Amount, p.RefundedAmount, p.Purpose, p.PaymentMethodID })
            .ToListAsync();
        var refundReservations = await db.PaymentRefundRequests.AsNoTracking()
            .Select(r => new { r.AmountMinor, r.Status }).ToListAsync();
        var reconciliationExceptions = await db.PaymentAttempts.AsNoTracking()
            .CountAsync(a => a.Status == "RequiresReconciliation" || a.ReconciliationStatus == "PendingReview");
        reconciliationExceptions += await db.PaymentProviderEvents.AsNoTracking()
            .CountAsync(e => (e.ProcessingStatus == "RequiresReconciliation" || e.ProcessingStatus == "Rejected") &&
                !db.PaymentAttempts.Any(a => a.Id == e.PaymentAttemptId &&
                    (a.Status == "RequiresReconciliation" || a.ReconciliationStatus == "PendingReview")));
        var clinics = await db.Clinics.ToListAsync();

        bool SuccessfullyPaid(int apptId) => payments.Any(p => p.AppointmentID == apptId
            && p.PaymentStatusID is Lookup.PayPaid or Lookup.PayPartial);

        // Settled payments = money actually moved online or at the desk (incl. later refunded ones).
        var settled = payments.Where(p => p.PaidAt != null).ToList();
        var byAppointmentClinic = appointments.ToDictionary(a => a.AppointmentID, a => a.ClinicID);
        decimal NetForClinic(int clinicId) => settled
            .Where(p => byAppointmentClinic.TryGetValue(p.AppointmentID, out var c) && c == clinicId)
            .Sum(p => p.Amount - p.RefundedAmount);

        var paidAppointments = appointments.Where(a => SuccessfullyPaid(a.AppointmentID)).ToList();
        var consultationValue = appointments.Sum(a =>
        {
            var terms = db.AppointmentFinancialTerms.FirstOrDefault(t => t.AppointmentID == a.AppointmentID);
            return terms?.ConsultationAmountMinor / 100m ?? a.ConsultationPrice;
        });
        var grossCaptured = settled.Sum(p => p.Amount);
        var confirmedRefunded = settled.Sum(p => p.RefundedAmount);
        var pendingReservations = refundReservations
            .Where(r => r.Status is "RefundPending" or "Unknown" or "ProviderConfirmed")
            .Sum(r => r.AmountMinor) / 100m;
        var byStatus = Enumerable.Range(1, 8).Select(id => new
        {
            status = Lookup.StatusName(id),
            count = appointments.Count(a => a.BookingStatusID == id)
        });
        return Ok(new
        {
            totalAppointments = appointments.Count,
            totalDoctors = await db.Doctors.CountAsync(d => d.IsActive),
            totalClinics = clinics.Count(c => c.IsActive),
            totalPatients = await db.Patients.CountAsync(),
            totalUsers = await db.Users.CountAsync(),
            consultationValue,
            revenue = grossCaptured - confirmedRefunded,
            grossRevenue = grossCaptured,
            refundedTotal = confirmedRefunded,
            grossCapturedFunds = grossCaptured,
            confirmedRefundedFunds = confirmedRefunded,
            netCapturedFunds = grossCaptured - confirmedRefunded,
            onlineDeposits = settled.Where(p => p.Purpose == PaymentModels.BookingDeposit).Sum(p => p.Amount),
            cashCollected = settled.Where(p => p.PaymentMethodID == Lookup.MethodCash).Sum(p => p.Amount),
            cashNetCollected = settled.Where(p => p.PaymentMethodID == Lookup.MethodCash)
                .Sum(p => p.Amount - p.RefundedAmount),
            pendingRefundReservations = pendingReservations,
            reconciliationExceptions,
            outstandingClinicBalances = appointments.Sum(a =>
            {
                var terms = db.AppointmentFinancialTerms.FirstOrDefault(t => t.AppointmentID == a.AppointmentID);
                var total = terms?.ConsultationAmountMinor / 100m ?? a.ConsultationPrice;
                var net = settled.Where(p => p.AppointmentID == a.AppointmentID).Sum(p => p.Amount - p.RefundedAmount);
                return a.BookingStatusID is Lookup.Cancelled or Lookup.Rescheduled or Lookup.NoShow ||
                    (a.BookingStatusID == Lookup.Completed && settled.Any(p => p.AppointmentID == a.AppointmentID && p.RefundedAmount > 0))
                    ? 0m : Math.Max(0m, total - net);
            }),
            paidCount = paidAppointments.Count,
            pendingHolds = appointments.Count(a => a.BookingStatusID == Lookup.Pending),
            fullyRefundedCancelledCount = appointments.Count(a =>
                a.BookingStatusID == Lookup.Cancelled && settled.Any(p => p.AppointmentID == a.AppointmentID) &&
                settled.Where(p => p.AppointmentID == a.AppointmentID).Sum(p => p.Amount - p.RefundedAmount) <= 0),
            byStatus,
            byClinic = clinics.Select(c =>
            {
                var list = appointments.Where(a => a.ClinicID == c.ClinicID).ToList();
                return new
                {
                    clinicId = c.ClinicID, clinicName = c.Name,
                    appointments = list.Count,
                    completed = list.Count(a => a.BookingStatusID == Lookup.Completed),
                    revenue = NetForClinic(c.ClinicID)
                };
            })
        });
    }
}
