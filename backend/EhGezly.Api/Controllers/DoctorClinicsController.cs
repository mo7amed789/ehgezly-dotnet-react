using System.Globalization;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>
/// The doctor adds and manages their OWN clinic(s) from the doctor portal —
/// the admin only approves the account, never has to create the clinic.
/// Rules:
/// - Approved + active doctors only (pending/rejected cannot sign in anyway,
///   and are refused here too; patients/receptionists lack the Doctor role).
/// - Creating a clinic links the doctor to it actively with their own
///   price/duration/daily cap and weekly schedule; sessions sync immediately
///   so the doctor becomes bookable in that clinic.
/// - A doctor edits only their own assignment (price/duration/cap/schedule)
///   and may deactivate/reactivate that assignment. The clinic's public
///   details (name/address/city/phone/email) are editable only by the doctor
///   who created the clinic, or when they are its sole linked doctor — a
///   shared clinic's details cannot be changed under the other doctors.
/// - A doctor can never link themselves to somebody else's clinic here;
///   joining an existing clinic stays an admin/approval-shortcut action.
/// - At most <see cref="MaxClinicsPerDoctor"/> clinic assignments per doctor.
/// </summary>
[ApiController]
[Route("api/doctor/clinics")]
[Authorize(Roles = "Doctor")]
public class DoctorClinicsController(AppDbContext db, AuditService? audit = null) : ControllerBase
{
    public const int MaxClinicsPerDoctor = 10;

    private int Uid => CurrentUser.Id(User);
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);

    private async Task<Doctor?> ApprovedDoctorAsync() =>
        await db.Doctors.Include(d => d.User)
            .FirstOrDefaultAsync(d => d.UserID == Uid && d.IsActive && d.User.IsActive &&
                d.ApprovalStatus == DoctorApprovalStatuses.Approved);

    private IActionResult NotApproved() => StatusCode(StatusCodes.Status403Forbidden,
        new { error = "حساب الطبيب غير مفعّل أو لم تتم الموافقة عليه بعد", code = "doctor_not_approved" });

    private async Task<bool> CanEditClinicDetailsAsync(Doctor doctor, Clinic clinic) =>
        clinic.CreatedByDoctorID == doctor.DoctorID ||
        !await db.DoctorClinics.AnyAsync(dc => dc.ClinicID == clinic.ClinicID &&
            dc.DoctorID != doctor.DoctorID);

    private static bool TryParseSchedule(MyClinicDto dto, out int[] days,
        out TimeOnly start, out TimeOnly end, out string? error)
    {
        days = (dto.WorkingDays is { Length: > 0 } given
            ? given.Distinct().OrderBy(d => d).ToArray()
            : new[] { 6, 0, 1, 2, 3, 4 }); // Saturday..Thursday
        start = new TimeOnly(17, 0);
        end = new TimeOnly(22, 0);
        error = null;
        if (days.Any(d => d is < 0 or > 6))
        {
            error = "أيام العمل غير صالحة";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(dto.StartTime) &&
            !TimeOnly.TryParseExact(dto.StartTime.Trim(), "HH:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
        {
            error = "وقت بداية العمل غير صالح";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(dto.EndTime) &&
            !TimeOnly.TryParseExact(dto.EndTime.Trim(), "HH:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
        {
            error = "وقت نهاية العمل غير صالح";
            return false;
        }
        if (end <= start || (end - start).TotalMinutes < dto.DurationMinutes)
        {
            error = "ساعات العمل يجب أن تكون أطول من مدة الكشف ونهايتها بعد بدايتها";
            return false;
        }
        return true;
    }

    private void ApplySchedule(Doctor doctor, int clinicId, MyClinicDto dto,
        int[] days, TimeOnly start, TimeOnly end, List<DoctorSchedule> existing)
    {
        var capacity = (int)((end - start).TotalMinutes / dto.DurationMinutes);
        if (dto.MaxPatientsPerDay is { } cap) capacity = Math.Min(capacity, cap);
        foreach (var day in days)
        {
            var schedule = existing.FirstOrDefault(s => s.DayOfWeek == day);
            if (schedule is null)
            {
                schedule = new DoctorSchedule
                {
                    DoctorID = doctor.DoctorID, ClinicID = clinicId, DayOfWeek = (byte)day
                };
                db.DoctorSchedules.Add(schedule);
                existing.Add(schedule);
            }
            schedule.StartTime = start;
            schedule.EndTime = end;
            schedule.SlotDurationMinutes = dto.DurationMinutes;
            schedule.MaxPatients = capacity;
            schedule.IsActive = true;
            schedule.UpdatedAt = DateTime.UtcNow;
        }
        foreach (var schedule in existing.Where(s => !days.Contains(s.DayOfWeek) && s.IsActive))
        {
            schedule.IsActive = false;
            schedule.UpdatedAt = DateTime.UtcNow;
        }
    }

    private async Task NotifyAdminsAsync(Doctor doctor, Clinic clinic, string eventKey)
    {
        var adminIds = await db.UserRoles
            .Where(ur => ur.RoleID == Lookup.RoleAdmin && ur.User.IsActive)
            .Select(ur => ur.UserID).ToListAsync();
        foreach (var adminId in adminIds)
            Mapping.Notify(db, adminId, "طبيب أضاف عيادة",
                $"أضاف د. {doctor.User.FullName} عيادة «{clinic.Name}» من بوابته وأصبح قابلًا للحجز فيها.",
                eventKey: eventKey);
    }

    private async Task<object> RowAsync(Doctor doctor, DoctorClinic assignment)
    {
        var clinic = assignment.Clinic;
        var schedules = await db.DoctorSchedules.AsNoTracking()
            .Where(s => s.DoctorID == doctor.DoctorID && s.ClinicID == clinic.ClinicID && s.IsActive)
            .OrderBy(s => s.DayOfWeek).ToListAsync();
        var first = schedules.FirstOrDefault();
        return new
        {
            clinicId = clinic.ClinicID,
            name = clinic.Name,
            address = clinic.Address,
            city = clinic.City,
            phone = clinic.Phone,
            email = clinic.Email,
            latitude = clinic.Latitude,
            longitude = clinic.Longitude,
            photos = await ClinicPhotos.ListAsync(db, clinic.ClinicID),
            clinicActive = clinic.IsActive,
            isCreator = clinic.CreatedByDoctorID == doctor.DoctorID,
            canEditClinicDetails = await CanEditClinicDetailsAsync(doctor, clinic),
            assignmentActive = assignment.IsActive,
            price = assignment.ConsultationPrice,
            durationMinutes = assignment.ConsultationDurationMinutes,
            maxPatientsPerDay = assignment.MaxPatientsPerDay,
            workingDays = schedules.Select(s => (int)s.DayOfWeek).ToArray(),
            startTime = first?.StartTime.ToString("HH:mm"),
            endTime = first?.EndTime.ToString("HH:mm"),
        };
    }

    [HttpGet]
    public async Task<IActionResult> Mine()
    {
        var doctor = await ApprovedDoctorAsync();
        if (doctor is null) return NotApproved();
        var assignments = await db.DoctorClinics.AsNoTracking()
            .Include(dc => dc.Clinic)
            .Where(dc => dc.DoctorID == doctor.DoctorID)
            .OrderBy(dc => dc.Clinic.Name).ToListAsync();
        var rows = new List<object>();
        foreach (var assignment in assignments) rows.Add(await RowAsync(doctor, assignment));
        return Ok(rows);
    }

    [HttpPost]
    public async Task<IActionResult> Create(MyClinicDto dto)
    {
        var doctor = await ApprovedDoctorAsync();
        if (doctor is null) return NotApproved();
        if (!ClinicCoordinates.IsValid(dto.Latitude, dto.Longitude))
            return BadRequest(new { error = ClinicCoordinates.ErrorMessage, code = ClinicCoordinates.ErrorCode });
        // Photos ride along with clinic creation: validate the whole set
        // before creating anything (atomic reject, no half-created clinic).
        if (ClinicPhotos.ValidateSet(dto.Photos) is { } photoError)
            return BadRequest(new { error = photoError.Error, code = photoError.Code });
        if (!TryParseSchedule(dto, out var days, out var start, out var end, out var error))
            return BadRequest(new { error, code = "invalid_schedule" });
        var name = dto.Name.Trim();
        var address = dto.Address.Trim();

        await using var tx = await db.Database.BeginTransactionAsync();
        // Clinic cap + duplicate check inside the transaction after touching the
        // doctor row (N-06 pattern): parallel creates serialize on SQLite's write
        // lock and re-count, instead of racing check-then-insert past the cap.
        await db.Doctors.Where(d => d.DoctorID == doctor.DoctorID)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.UpdatedAt, d => d.UpdatedAt));
        if (await db.DoctorClinics.CountAsync(dc => dc.DoctorID == doctor.DoctorID) >= MaxClinicsPerDoctor)
        {
            await tx.RollbackAsync();
            return Conflict(new
            {
                error = $"وصلت إلى الحد الأقصى ({MaxClinicsPerDoctor} عيادات). تواصل مع إدارة المنصة إن احتجت أكثر.",
                code = "clinic_limit"
            });
        }
        if (await db.Clinics.AnyAsync(c => c.CreatedByDoctorID == doctor.DoctorID &&
                c.Name == name && c.Address == address))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "لديك عيادة بنفس الاسم والعنوان بالفعل", code = "duplicate_clinic" });
        }
        var clinic = new Clinic
        {
            Name = name,
            Address = address,
            City = string.IsNullOrWhiteSpace(dto.City) ? null : dto.City.Trim(),
            Phone = string.IsNullOrWhiteSpace(dto.Phone) ? null : dto.Phone.Trim(), // never publish personal phone
            Email = string.IsNullOrWhiteSpace(dto.Email) ? null : dto.Email.Trim(), // never publish personal email
            Latitude = dto.Latitude,
            Longitude = dto.Longitude,
            CreatedByDoctorID = doctor.DoctorID,
            IsActive = true
        };
        db.Clinics.Add(clinic);
        await db.SaveChangesAsync();
        if (dto.Photos is { Count: > 0 })
            ClinicPhotos.AddSet(db, clinic.ClinicID, dto.Photos);
        var assignment = new DoctorClinic
        {
            DoctorID = doctor.DoctorID,
            ClinicID = clinic.ClinicID,
            ConsultationPrice = dto.Price,
            ConsultationDurationMinutes = dto.DurationMinutes,
            MaxPatientsPerDay = dto.MaxPatientsPerDay,
            IsActive = true
        };
        db.DoctorClinics.Add(assignment);
        ApplySchedule(doctor, clinic.ClinicID, dto, days, start, end, new List<DoctorSchedule>());
        Audit.Record(AuditActions.ClinicCreated, "Clinic", clinic.ClinicID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?> { ["clinicId"] = clinic.ClinicID, ["doctorId"] = doctor.DoctorID });
        Audit.Record(AuditActions.AssignmentCreated, "DoctorClinic",
            $"{doctor.DoctorID}:{clinic.ClinicID}", AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["clinicId"] = clinic.ClinicID, ["doctorId"] = doctor.DoctorID,
                ["price"] = dto.Price, ["durationMinutes"] = dto.DurationMinutes
            });
        await NotifyAdminsAsync(doctor, clinic, $"doctor-clinic-created:{clinic.ClinicID}");
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        db.ChangeTracker.Clear();
        var saved = await db.DoctorClinics.AsNoTracking().Include(dc => dc.Clinic)
            .FirstAsync(dc => dc.DoctorID == doctor.DoctorID && dc.ClinicID == clinic.ClinicID);
        return StatusCode(StatusCodes.Status201Created,
            new { clinic = await RowAsync(doctor, saved), sync });
    }

    [HttpPut("{clinicId:int}")]
    public async Task<IActionResult> Update(int clinicId, MyClinicDto dto)
    {
        var doctor = await ApprovedDoctorAsync();
        if (doctor is null) return NotApproved();
        if (!ClinicCoordinates.IsValid(dto.Latitude, dto.Longitude))
            return BadRequest(new { error = ClinicCoordinates.ErrorMessage, code = ClinicCoordinates.ErrorCode });
        if (ClinicPhotos.ValidateSet(dto.Photos) is { } photoError)
            return BadRequest(new { error = photoError.Error, code = photoError.Code });
        if (!TryParseSchedule(dto, out var days, out var start, out var end, out var error))
            return BadRequest(new { error, code = "invalid_schedule" });
        var assignment = await db.DoctorClinics.Include(dc => dc.Clinic)
            .FirstOrDefaultAsync(dc => dc.DoctorID == doctor.DoctorID && dc.ClinicID == clinicId);
        if (assignment is null)
            return NotFound(new { error = "هذه ليست من عياداتك", code = "clinic_not_mine" });
        var clinic = assignment.Clinic;
        var name = dto.Name.Trim();
        var address = dto.Address.Trim();
        var city = string.IsNullOrWhiteSpace(dto.City) ? null : dto.City.Trim();
        var phone = string.IsNullOrWhiteSpace(dto.Phone) ? null : dto.Phone.Trim();
        var email = string.IsNullOrWhiteSpace(dto.Email) ? null : dto.Email.Trim();
        // The map pin is a public clinic detail like name/address: changing it
        // on a shared clinic needs creator/sole-doctor rights (guard below).
        // Photos are public clinic details too: replacing the set on a shared
        // clinic needs creator/sole-doctor rights (same guard as the pin).
        var photosChanged = dto.Photos is not null &&
            await ClinicPhotos.SetDiffersAsync(db, clinic.ClinicID, dto.Photos);
        var detailsChanged = clinic.Name != name || clinic.Address != address ||
            clinic.City != city || clinic.Phone != phone || clinic.Email != email ||
            clinic.Latitude != dto.Latitude || clinic.Longitude != dto.Longitude ||
            photosChanged;
        if (detailsChanged && !await CanEditClinicDetailsAsync(doctor, clinic))
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "هذه عيادة مشتركة؛ يمكنك تعديل سعرك وجدولك وارتباطك فقط، وبيانات العيادة العامة يعدّلها منشئها أو إدارة المنصة.",
                code = "clinic_shared_readonly"
            });

        await using var tx = await db.Database.BeginTransactionAsync();
        if (detailsChanged)
        {
            clinic.Name = name;
            clinic.Address = address;
            clinic.City = city;
            clinic.Phone = phone;
            clinic.Email = email;
            clinic.Latitude = dto.Latitude;
            clinic.Longitude = dto.Longitude;
            clinic.UpdatedAt = DateTime.UtcNow;
            if (photosChanged)
                await ClinicPhotos.ReplaceSetAsync(db, clinic.ClinicID, dto.Photos!);
            Audit.Record(AuditActions.ClinicUpdated, "Clinic", clinic.ClinicID.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?> { ["clinicId"] = clinic.ClinicID, ["doctorId"] = doctor.DoctorID });
        }
        assignment.ConsultationPrice = dto.Price;
        assignment.ConsultationDurationMinutes = dto.DurationMinutes;
        assignment.MaxPatientsPerDay = dto.MaxPatientsPerDay;
        assignment.UpdatedAt = DateTime.UtcNow;
        var existing = await db.DoctorSchedules
            .Where(s => s.DoctorID == doctor.DoctorID && s.ClinicID == clinicId).ToListAsync();
        ApplySchedule(doctor, clinicId, dto, days, start, end, existing);
        Audit.Record(AuditActions.AssignmentUpdated, "DoctorClinic",
            $"{doctor.DoctorID}:{clinicId}", AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["clinicId"] = clinicId, ["doctorId"] = doctor.DoctorID,
                ["price"] = dto.Price, ["durationMinutes"] = dto.DurationMinutes
            });
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        db.ChangeTracker.Clear();
        var saved = await db.DoctorClinics.AsNoTracking().Include(dc => dc.Clinic)
            .FirstAsync(dc => dc.DoctorID == doctor.DoctorID && dc.ClinicID == clinicId);
        return Ok(new { clinic = await RowAsync(doctor, saved), sync });
    }

    [HttpPost("{clinicId:int}/active")]
    public async Task<IActionResult> SetAssignmentActive(int clinicId, ActiveDto dto)
    {
        var doctor = await ApprovedDoctorAsync();
        if (doctor is null) return NotApproved();
        var assignment = await db.DoctorClinics.Include(dc => dc.Clinic)
            .FirstOrDefaultAsync(dc => dc.DoctorID == doctor.DoctorID && dc.ClinicID == clinicId);
        if (assignment is null)
            return NotFound(new { error = "هذه ليست من عياداتك", code = "clinic_not_mine" });
        await using var tx = await db.Database.BeginTransactionAsync();
        assignment.IsActive = dto.IsActive;
        assignment.UpdatedAt = DateTime.UtcNow;
        Audit.Record(dto.IsActive ? AuditActions.AssignmentActivated : AuditActions.AssignmentDeactivated,
            "DoctorClinic", $"{doctor.DoctorID}:{clinicId}", AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["clinicId"] = clinicId, ["doctorId"] = doctor.DoctorID, ["isActive"] = dto.IsActive
            });
        await db.SaveChangesAsync();
        // Sync closes/opens the generated sessions, so deactivating the link
        // immediately stops new bookings in this clinic (history is kept).
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { clinicId, assignmentActive = assignment.IsActive, sync });
    }

    // ---------- Clinic location photos (doctor, own clinic only) ----------
    // Same rule as the other public clinic details: the creator (or sole
    // linked doctor) manages photos; a shared clinic's photos are read-only
    // for the other doctors. No assignment at all -> 404 clinic_not_mine.
    private async Task<(Doctor? Doctor, Clinic? Clinic, IActionResult? Error)>
        PhotoAccessAsync(int clinicId, bool write)
    {
        var doctor = await ApprovedDoctorAsync();
        if (doctor is null) return (null, null, NotApproved());
        var assignment = await db.DoctorClinics.Include(dc => dc.Clinic)
            .FirstOrDefaultAsync(dc => dc.DoctorID == doctor.DoctorID && dc.ClinicID == clinicId);
        if (assignment is null)
            return (null, null, NotFound(new { error = "هذه ليست من عياداتك", code = "clinic_not_mine" }));
        if (write && !await CanEditClinicDetailsAsync(doctor, assignment.Clinic))
            return (null, null, StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "هذه عيادة مشتركة؛ صور موقعها يعدّلها منشئها أو إدارة المنصة فقط.",
                code = "clinic_shared_readonly"
            }));
        return (doctor, assignment.Clinic, null);
    }

    [HttpGet("{clinicId:int}/photos")]
    public async Task<IActionResult> Photos(int clinicId)
    {
        var (_, _, error) = await PhotoAccessAsync(clinicId, write: false);
        if (error is not null) return error;
        return Ok(await ClinicPhotos.ListAsync(db, clinicId));
    }

    [HttpPost("{clinicId:int}/photos")]
    public async Task<IActionResult> AddPhoto(int clinicId, ClinicPhotoDto dto)
    {
        var (doctor, _, error) = await PhotoAccessAsync(clinicId, write: true);
        if (error is not null) return error;
        var (status, body) = await ClinicPhotos.AddOneAsync(db, clinicId, dto, photo =>
            Audit.Record(AuditActions.ClinicPhotoAdded, "ClinicPhoto",
                photo.ClinicPhotoID.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["clinicId"] = clinicId, ["doctorId"] = doctor!.DoctorID,
                    ["photoId"] = photo.ClinicPhotoID, ["photoKind"] = photo.Kind
                }));
        return StatusCode(status, body);
    }

    [HttpDelete("{clinicId:int}/photos/{photoId:int}")]
    public async Task<IActionResult> DeletePhoto(int clinicId, int photoId)
    {
        var (doctor, _, error) = await PhotoAccessAsync(clinicId, write: true);
        if (error is not null) return error;
        var (status, body) = await ClinicPhotos.DeleteOneAsync(db, clinicId, photoId, photo =>
            Audit.Record(AuditActions.ClinicPhotoDeleted, "ClinicPhoto",
                photo.ClinicPhotoID.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["clinicId"] = clinicId, ["doctorId"] = doctor!.DoctorID,
                    ["photoId"] = photo.ClinicPhotoID, ["photoKind"] = photo.Kind
                }));
        return StatusCode(status, body);
    }

    [HttpPut("{clinicId:int}/photos/order")]
    public async Task<IActionResult> ReorderPhotos(int clinicId, ClinicPhotoOrderDto dto)
    {
        var (doctor, _, error) = await PhotoAccessAsync(clinicId, write: true);
        if (error is not null) return error;
        var (status, body) = await ClinicPhotos.ReorderAsync(db, clinicId, dto.PhotoIds, () =>
            Audit.Record(AuditActions.ClinicPhotosReordered, "Clinic", clinicId.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["clinicId"] = clinicId, ["doctorId"] = doctor!.DoctorID
                }));
        return StatusCode(status, body);
    }
}
