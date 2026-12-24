using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>Read access to weekly doctor schedules + date exceptions for staff portals.</summary>
[ApiController]
[Route("api/schedules")]
[Authorize(Roles = "PlatformAdmin,Doctor,Receptionist")]
public class SchedulesController(AppDbContext db) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private static string HhMm(TimeOnly t) => t.ToString("HH:mm");

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int? doctorId, [FromQuery] int? clinicId)
    {
        var q = db.DoctorSchedules
            .Include(s => s.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(s => s.DoctorClinic).ThenInclude(dc => dc.Clinic)
            .AsQueryable();
        if (!User.IsInRole("PlatformAdmin"))
        {
            // B-28 union scope.
            var myDoctorId = User.IsInRole("Doctor")
                ? await db.Doctors.Where(d => d.UserID == Uid && d.IsActive)
                    .Select(d => (int?)d.DoctorID).FirstOrDefaultAsync() : null;
            var clinicIds = User.IsInRole("Receptionist")
                ? await Mapping.ReceptionistClinicIds(db, Uid) : new List<int>();
            q = q.Where(s => s.DoctorID == myDoctorId || clinicIds.Contains(s.ClinicID));
        }
        if (doctorId.HasValue) q = q.Where(s => s.DoctorID == doctorId.Value);
        if (clinicId.HasValue) q = q.Where(s => s.ClinicID == clinicId.Value);

        var (skip, take) = Pagination.From(HttpContext, defaultTake: 300);
        Pagination.SetTotal(HttpContext, await q.CountAsync());
        var schedules = await q.AsNoTracking().OrderBy(s => s.DoctorID).ThenBy(s => s.DayOfWeek).ThenBy(s => s.StartTime)
            .Skip(skip).Take(take).ToListAsync();

        var exQuery = db.DoctorScheduleExceptions
            .Include(e => e.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(e => e.DoctorClinic).ThenInclude(dc => dc.Clinic)
            .AsQueryable();
        if (!User.IsInRole("PlatformAdmin"))
        {
            // B-28 union scope.
            var myDoctorId = User.IsInRole("Doctor")
                ? await db.Doctors.Where(d => d.UserID == Uid && d.IsActive)
                    .Select(d => (int?)d.DoctorID).FirstOrDefaultAsync() : null;
            var clinicIds = User.IsInRole("Receptionist")
                ? await Mapping.ReceptionistClinicIds(db, Uid) : new List<int>();
            exQuery = exQuery.Where(e => e.DoctorID == myDoctorId || clinicIds.Contains(e.ClinicID));
        }
        if (doctorId.HasValue) exQuery = exQuery.Where(e => e.DoctorID == doctorId.Value);
        if (clinicId.HasValue) exQuery = exQuery.Where(e => e.ClinicID == clinicId.Value);
        var exceptions = await exQuery.AsNoTracking()
            .Where(e => e.ExceptionDate >= CairoTime.Today &&
                        e.ExceptionDate <= CairoTime.Today.AddDays(90))
            .OrderBy(e => e.ExceptionDate).ThenBy(e => e.StartTime)
            .Take(300).ToListAsync();

        return Ok(new
        {
            schedules = schedules.Select(s => new
            {
                scheduleId = s.ScheduleID,
                doctorId = s.DoctorID,
                clinicId = s.ClinicID,
                doctorName = s.DoctorClinic.Doctor.User.FullName,
                clinicName = s.DoctorClinic.Clinic.Name,
                dayOfWeek = (int)s.DayOfWeek,
                startTime = HhMm(s.StartTime),
                endTime = HhMm(s.EndTime),
                slotDurationMinutes = s.SlotDurationMinutes,
                maxPatients = s.MaxPatients,
                isActive = s.IsActive
            }),
            exceptions = exceptions.Select(e => new
            {
                exceptionId = e.ExceptionID,
                doctorId = e.DoctorID,
                clinicId = e.ClinicID,
                doctorName = e.DoctorClinic.Doctor.User.FullName,
                clinicName = e.DoctorClinic.Clinic.Name,
                date = e.ExceptionDate.ToString("yyyy-MM-dd"),
                startTime = e.StartTime is null ? null : HhMm(e.StartTime.Value),
                endTime = e.EndTime is null ? null : HhMm(e.EndTime.Value),
                isAvailable = e.IsAvailable,
                // Low-11: free-text reason only for admin / the doctor themself.
                reason = User.IsInRole("PlatformAdmin") || User.IsInRole("Doctor") ? e.Reason : null
            })
        });
    }
}

/// <summary>Platform admin CRUD for DoctorSchedules and DoctorScheduleExceptions (drives session generation).</summary>
[ApiController]
[Route("api/admin")]
[Authorize(Roles = "PlatformAdmin")]
public class AdminSchedulesController(AppDbContext db, AuditService? audit = null) : ControllerBase
{
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);

    private static bool TryTime(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out time);
    private static string HhMm(TimeOnly t) => t.ToString("HH:mm");

    private async Task<object> ScheduleView(int id) => await db.DoctorSchedules
        .Where(s => s.ScheduleID == id)
        .Select(s => new
        {
            scheduleId = s.ScheduleID,
            doctorId = s.DoctorID,
            clinicId = s.ClinicID,
            doctorName = s.DoctorClinic.Doctor.User.FullName,
            clinicName = s.DoctorClinic.Clinic.Name,
            dayOfWeek = (int)s.DayOfWeek,
            startTime = HhMm(s.StartTime),
            endTime = HhMm(s.EndTime),
            slotDurationMinutes = s.SlotDurationMinutes,
            maxPatients = s.MaxPatients,
            isActive = s.IsActive
        }).FirstAsync();

    [HttpPost("schedules")]
    public async Task<IActionResult> CreateSchedule(ScheduleDto dto)
    {
        if (!TryTime(dto.StartTime, out var start) || !TryTime(dto.EndTime, out var end))
            return BadRequest(new { error = "صيغة الوقت غير صالحة (HH:mm)" });
        if (end <= start)
            return BadRequest(new { error = "وقت الانتهاء يجب أن يكون بعد وقت البدء" });
        if (dto.DayOfWeek is < 0 or > 6)
            return BadRequest(new { error = "يوم الأسبوع غير صالح" });
        if (dto.MaxPatients is <= 0)
            return BadRequest(new { error = "الحد الأقصى للمرضى يجب أن يكون أكبر من صفر" });

        var assignment = await db.DoctorClinics.FirstOrDefaultAsync(dc =>
            dc.DoctorID == dto.DoctorID && dc.ClinicID == dto.ClinicID && dc.IsActive &&
            dc.Doctor.IsActive && dc.Doctor.User.IsActive && dc.Clinic.IsActive);
        if (assignment is null)
            return BadRequest(new { error = "الطبيب غير مرتبط بهذه العيادة" });

        // A doctor cannot be in two places at once: reject time overlap on the same weekday across ALL clinics.
        var overlap = await db.DoctorSchedules.AnyAsync(s =>
            s.DoctorID == dto.DoctorID && s.DayOfWeek == (byte)dto.DayOfWeek && s.IsActive
            && s.StartTime < end && s.EndTime > start);
        if (overlap)
            return Conflict(new { error = "يوجد تعارض مع جدول آخر للطبيب في نفس اليوم" });

        var schedule = new DoctorSchedule
        {
            DoctorID = dto.DoctorID,
            ClinicID = dto.ClinicID,
            DayOfWeek = (byte)dto.DayOfWeek,
            StartTime = start,
            EndTime = end,
            SlotDurationMinutes = dto.SlotDurationMinutes,
            MaxPatients = dto.MaxPatients,
            IsActive = true
        };
        // Schedule row + its audit record commit atomically before sessions are reconciled.
        await using var tx = await db.Database.BeginTransactionAsync();
        db.DoctorSchedules.Add(schedule);
        await db.SaveChangesAsync();
        Audit.Record(AuditActions.ScheduleCreated, "DoctorSchedule", schedule.ScheduleID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["scheduleId"] = schedule.ScheduleID,
                ["doctorId"] = schedule.DoctorID,
                ["clinicId"] = schedule.ClinicID,
                ["dayOfWeek"] = (int)schedule.DayOfWeek,
                ["startTime"] = HhMm(schedule.StartTime),
                ["endTime"] = HhMm(schedule.EndTime),
                ["slotDurationMinutes"] = schedule.SlotDurationMinutes,
                ["maxPatients"] = schedule.MaxPatients,
                ["isActive"] = schedule.IsActive,
            });
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db); // B-48 same transaction
        await tx.CommitAsync();
        return Ok(new { schedule = await ScheduleView(schedule.ScheduleID), sync });
    }

    [HttpPut("schedules/{id:int}")]
    public async Task<IActionResult> UpdateSchedule(int id, ScheduleDto dto)
    {
        var schedule = await db.DoctorSchedules.FirstOrDefaultAsync(s => s.ScheduleID == id);
        if (schedule is null) return NotFound(new { error = "الجدول غير موجود" });
        // B-48: doctor/clinic are immutable here; reject instead of silently ignoring.
        if (dto.DoctorID != schedule.DoctorID || dto.ClinicID != schedule.ClinicID)
            return BadRequest(new { error = "لا يمكن تغيير الطبيب أو العيادة من هذا المسار", code = "schedule_owner_immutable" });
        if (!TryTime(dto.StartTime, out var start) || !TryTime(dto.EndTime, out var end))
            return BadRequest(new { error = "صيغة الوقت غير صالحة (HH:mm)" });
        if (end <= start)
            return BadRequest(new { error = "وقت الانتهاء يجب أن يكون بعد وقت البدء" });
        if (dto.DayOfWeek is < 0 or > 6)
            return BadRequest(new { error = "يوم الأسبوع غير صالح" });
        if (dto.MaxPatients is <= 0)
            return BadRequest(new { error = "الحد الأقصى للمرضى يجب أن يكون أكبر من صفر" });

        var overlap = await db.DoctorSchedules.AnyAsync(s =>
            s.DoctorID == schedule.DoctorID && s.ScheduleID != id
            && s.DayOfWeek == (byte)dto.DayOfWeek && s.IsActive
            && s.StartTime < end && s.EndTime > start);
        if (overlap)
            return Conflict(new { error = "يوجد تعارض مع جدول آخر للطبيب في نفس اليوم" });

        var before = new
        {
            schedule.DayOfWeek, schedule.StartTime, schedule.EndTime,
            schedule.SlotDurationMinutes, schedule.MaxPatients, schedule.IsActive
        };
        schedule.DayOfWeek = (byte)dto.DayOfWeek;
        schedule.StartTime = start;
        schedule.EndTime = end;
        schedule.SlotDurationMinutes = dto.SlotDurationMinutes;
        schedule.MaxPatients = dto.MaxPatients;
        schedule.IsActive = dto.IsActive ?? schedule.IsActive; // B-48: null preserves
        schedule.UpdatedAt = DateTime.UtcNow;
        Audit.Record(AuditActions.ScheduleUpdated, "DoctorSchedule", schedule.ScheduleID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["scheduleId"] = schedule.ScheduleID,
                ["doctorId"] = schedule.DoctorID,
                ["clinicId"] = schedule.ClinicID,
                ["dayOfWeek"] = (int)schedule.DayOfWeek,
                ["previousStatus"] = before.IsActive ? "Active" : "Inactive",
                ["newStatus"] = schedule.IsActive ? "Active" : "Inactive",
                ["startTime"] = HhMm(start),
                ["endTime"] = HhMm(end),
                ["slotDurationMinutes"] = schedule.SlotDurationMinutes,
                ["maxPatients"] = schedule.MaxPatients,
                ["isActive"] = schedule.IsActive,
            });
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { schedule = await ScheduleView(schedule.ScheduleID), sync });
    }

    [HttpDelete("schedules/{id:int}")]
    public async Task<IActionResult> DeleteSchedule(int id)
    {
        var schedule = await db.DoctorSchedules.FirstOrDefaultAsync(s => s.ScheduleID == id);
        if (schedule is null) return NotFound(new { error = "الجدول غير موجود" });
        // Soft delete: sessions that already have bookings must keep their ScheduleID reference.
        schedule.IsActive = false;
        schedule.UpdatedAt = DateTime.UtcNow;
        Audit.Record(AuditActions.ScheduleDeactivated, "DoctorSchedule", schedule.ScheduleID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["scheduleId"] = schedule.ScheduleID,
                ["doctorId"] = schedule.DoctorID,
                ["clinicId"] = schedule.ClinicID,
                ["isActive"] = false,
                ["previousStatus"] = "Active",
                ["newStatus"] = "Inactive",
            });
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { ok = true, sync });
    }

    [HttpPost("schedule-exceptions")]
    public async Task<IActionResult> AddException(ScheduleExceptionDto dto)
    {
        if (!DateOnly.TryParseExact(dto.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date))
            return BadRequest(new { error = "التاريخ غير صالح (yyyy-MM-dd)" });
        if (date < CairoTime.Today)
            return BadRequest(new { error = "لا يمكن إضافة استثناء في تاريخ ماضٍ" });
        var assignment = await db.DoctorClinics.FirstOrDefaultAsync(dc =>
            dc.DoctorID == dto.DoctorID && dc.ClinicID == dto.ClinicID && dc.IsActive &&
            dc.Doctor.IsActive && dc.Doctor.User.IsActive && dc.Clinic.IsActive);
        if (assignment is null)
            return BadRequest(new { error = "الطبيب غير مرتبط بهذه العيادة" });

        bool hasStart = !string.IsNullOrWhiteSpace(dto.StartTime);
        bool hasEnd = !string.IsNullOrWhiteSpace(dto.EndTime);
        if (hasStart != hasEnd)
            return BadRequest(new { error = "حدد وقت البدء والانتهاء معاً أو اتركهما فارغين ليوم إجازة كامل" });
        TimeOnly? start = null, end = null;
        if (hasStart)
        {
            if (!TryTime(dto.StartTime, out var st) || !TryTime(dto.EndTime, out var en))
                return BadRequest(new { error = "صيغة الوقت غير صالحة (HH:mm)" });
            if (en <= st)
                return BadRequest(new { error = "وقت الانتهاء يجب أن يكون بعد وقت البدء" });
            start = st; end = en;
        }
        else if (dto.IsAvailable)
        {
            return BadRequest(new { error = "الوردية الإضافية تحتاج وقت بدء وانتهاء" });
        }

        // B-31: overlapping exceptions for the same doctor/clinic/date are rejected.
        var exceptionOverlap = await db.DoctorScheduleExceptions.AnyAsync(e =>
            e.DoctorID == dto.DoctorID && e.ClinicID == dto.ClinicID && e.ExceptionDate == date &&
            (e.StartTime == null || start == null ||
             (e.StartTime < end && start < e.EndTime)));
        if (exceptionOverlap)
            return Conflict(new { error = "يوجد استثناء متداخل في نفس اليوم", code = "exception_overlap" });

        var exception = new DoctorScheduleException
        {
            DoctorID = dto.DoctorID,
            ClinicID = dto.ClinicID,
            ExceptionDate = date,
            StartTime = start,
            EndTime = end,
            IsAvailable = dto.IsAvailable,
            Reason = dto.Reason?.Trim()
        };
        // Exception row + audit record commit atomically; the free-text reason is never audited.
        await using var tx = await db.Database.BeginTransactionAsync();
        db.DoctorScheduleExceptions.Add(exception);
        await db.SaveChangesAsync();
        Audit.Record(AuditActions.ScheduleExceptionCreated, "DoctorScheduleException",
            exception.ExceptionID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["exceptionId"] = exception.ExceptionID,
                ["doctorId"] = exception.DoctorID,
                ["clinicId"] = exception.ClinicID,
                ["date"] = exception.ExceptionDate,
                ["startTime"] = start is null ? null : HhMm(start.Value),
                ["endTime"] = end is null ? null : HhMm(end.Value),
                ["isAvailable"] = exception.IsAvailable,
            });
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new
        {
            exception = new
            {
                exceptionId = exception.ExceptionID,
                doctorId = exception.DoctorID,
                clinicId = exception.ClinicID,
                date = exception.ExceptionDate.ToString("yyyy-MM-dd"),
                startTime = exception.StartTime is null ? null : HhMm(exception.StartTime.Value),
                endTime = exception.EndTime is null ? null : HhMm(exception.EndTime.Value),
                isAvailable = exception.IsAvailable,
                reason = exception.Reason
            },
            sync
        });
    }

    [HttpDelete("schedule-exceptions/{id:int}")]
    public async Task<IActionResult> DeleteException(int id)
    {
        var exception = await db.DoctorScheduleExceptions.FirstOrDefaultAsync(e => e.ExceptionID == id);
        if (exception is null) return NotFound(new { error = "الاستثناء غير موجود" });
        db.DoctorScheduleExceptions.Remove(exception);
        Audit.Record(AuditActions.ScheduleExceptionDeleted, "DoctorScheduleException", exception.ExceptionID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["exceptionId"] = exception.ExceptionID,
                ["doctorId"] = exception.DoctorID,
                ["clinicId"] = exception.ClinicID,
                ["date"] = exception.ExceptionDate,
                ["isAvailable"] = exception.IsAvailable,
            });
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { ok = true, sync });
    }

    /// <summary>Reconcile sessions with schedules/exceptions and expire stale payment holds on demand.</summary>
    [HttpPost("sessions/sync")]
    public async Task<IActionResult> Sync()
    {
        // Reconciliation, hold expiry and the manual summary audit record commit atomically.
        await using var tx = await db.Database.BeginTransactionAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        var expired = await SchedulingService.ExpireHoldsAsync(db, "manual_sync");
        Audit.Record(AuditActions.SessionsSynced, "DoctorSession", null, AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["trigger"] = "manual",
                ["added"] = sync.Added,
                ["updated"] = sync.Updated,
                ["adopted"] = sync.Adopted,
                ["removed"] = sync.Removed,
                ["kept"] = sync.Kept,
                ["expiredCount"] = expired,
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new
        {
            added = sync.Added, updated = sync.Updated, adopted = sync.Adopted,
            removed = sync.Removed, kept = sync.Kept, notified = sync.Notified,
            expiredHolds = expired
        });
    }
}

/// <summary>Doctor manages exceptions (day off / partial block / extra shift)
/// for their OWN clinic assignments only. Weekly pattern is edited from
/// «عياداتي»; sessions regenerate automatically after every change.</summary>
[ApiController]
[Route("api/doctor/schedule-exceptions")]
[Authorize(Roles = "Doctor")]
public class DoctorScheduleExceptionsController(AppDbContext db, AuditService? audit = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);
    private static string HhMm(TimeOnly t) => t.ToString("HH:mm");

    private async Task<Doctor?> MyDoctorAsync() => await db.Doctors
        .FirstOrDefaultAsync(d => d.UserID == Uid && d.IsActive && d.User.IsActive &&
                                  d.ApprovalStatus == DoctorApprovalStatuses.Approved);

    [HttpPost]
    public async Task<IActionResult> Add(ScheduleExceptionDto dto)
    {
        var doctor = await MyDoctorAsync();
        if (doctor is null)
            return StatusCode(StatusCodes.Status403Forbidden,
                new { error = "حساب الطبيب غير مفعّل", code = "doctor_not_approved" });
        dto.DoctorID = doctor.DoctorID; // never trust a client-supplied doctor id
        if (!DateOnly.TryParseExact(dto.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date))
            return BadRequest(new { error = "التاريخ غير صالح (yyyy-MM-dd)" });
        if (date < CairoTime.Today)
            return BadRequest(new { error = "لا يمكن إضافة استثناء في تاريخ ماضٍ" });
        var assignment = await db.DoctorClinics.FirstOrDefaultAsync(dc =>
            dc.DoctorID == doctor.DoctorID && dc.ClinicID == dto.ClinicID && dc.IsActive &&
            dc.Clinic.IsActive);
        if (assignment is null)
            return BadRequest(new { error = "أنت غير مرتبط بهذه العيادة" });
        bool hasStart = !string.IsNullOrWhiteSpace(dto.StartTime);
        bool hasEnd = !string.IsNullOrWhiteSpace(dto.EndTime);
        if (hasStart != hasEnd)
            return BadRequest(new { error = "حدد وقت البدء والانتهاء معاً أو اتركهما فارغين ليوم إجازة كامل" });
        TimeOnly? start = null, end = null;
        if (hasStart)
        {
            if (!TimeOnly.TryParseExact(dto.StartTime, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var st) ||
                !TimeOnly.TryParseExact(dto.EndTime, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var en))
                return BadRequest(new { error = "صيغة الوقت غير صالحة (HH:mm)" });
            if (en <= st) return BadRequest(new { error = "وقت الانتهاء يجب أن يكون بعد وقت البدء" });
            start = st; end = en;
        }
        else if (dto.IsAvailable)
            return BadRequest(new { error = "الوردية الإضافية تحتاج وقت بدء وانتهاء" });
        var overlap = await db.DoctorScheduleExceptions.AnyAsync(e =>
            e.DoctorID == doctor.DoctorID && e.ClinicID == dto.ClinicID && e.ExceptionDate == date &&
            (e.StartTime == null || start == null || (e.StartTime < end && start < e.EndTime)));
        if (overlap)
            return Conflict(new { error = "يوجد استثناء متداخل في نفس اليوم", code = "exception_overlap" });
        var exception = new DoctorScheduleException
        {
            DoctorID = doctor.DoctorID, ClinicID = dto.ClinicID, ExceptionDate = date,
            StartTime = start, EndTime = end, IsAvailable = dto.IsAvailable,
            Reason = dto.Reason?.Trim()
        };
        await using var tx = await db.Database.BeginTransactionAsync();
        db.DoctorScheduleExceptions.Add(exception);
        await db.SaveChangesAsync();
        Audit.Record(AuditActions.ScheduleExceptionCreated, "DoctorScheduleException",
            exception.ExceptionID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["exceptionId"] = exception.ExceptionID, ["doctorId"] = exception.DoctorID,
                ["clinicId"] = exception.ClinicID, ["date"] = exception.ExceptionDate,
                ["startTime"] = start is null ? null : HhMm(start.Value),
                ["endTime"] = end is null ? null : HhMm(end.Value),
                ["isAvailable"] = exception.IsAvailable,
            });
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { exceptionId = exception.ExceptionID, sync });
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var doctor = await MyDoctorAsync();
        if (doctor is null)
            return StatusCode(StatusCodes.Status403Forbidden,
                new { error = "حساب الطبيب غير مفعّل", code = "doctor_not_approved" });
        var exception = await db.DoctorScheduleExceptions
            .FirstOrDefaultAsync(e => e.ExceptionID == id && e.DoctorID == doctor.DoctorID);
        if (exception is null) return NotFound(new { error = "الاستثناء غير موجود" });
        db.DoctorScheduleExceptions.Remove(exception);
        Audit.Record(AuditActions.ScheduleExceptionDeleted, "DoctorScheduleException",
            exception.ExceptionID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["exceptionId"] = exception.ExceptionID, ["doctorId"] = exception.DoctorID,
                ["clinicId"] = exception.ClinicID, ["date"] = exception.ExceptionDate,
                ["isAvailable"] = exception.IsAvailable,
            });
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { ok = true, sync });
    }
}
