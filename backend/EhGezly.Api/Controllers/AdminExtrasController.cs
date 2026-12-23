using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>Admin completeness: users, receptionists, doctor-clinic assignments, reviews, contact inbox.</summary>
[ApiController]
[Route("api/admin")]
[Authorize(Roles = "PlatformAdmin")]
public class AdminExtrasController(AppDbContext db, AuditService? audit = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private AuditService? _audit = audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext);

    // B-29/B-41: admin lists are paginated and bulk-PII reads are audited.
    private async Task AuditListReadAsync(string entityType, int count)
    {
        var entry = Audit.Record(AuditActions.PiiListViewed, entityType, null, AuditOutcomes.Success,
            new Dictionary<string, object?> { ["count"] = count });
        await Audit.TrySaveStandaloneAsync(entry);
    }

    // ---------- Users ----------
    [HttpGet("users")]
    public async Task<IActionResult> Users()
    {
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await db.Users.CountAsync());
        var rows = await db.Users.AsNoTracking()
        .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
        .OrderBy(u => u.UserID).Skip(skip).Take(take)
        .Select(u => new
        {
            id = u.UserID,
            fullName = u.FullName,
            email = u.Email,
            phone = u.Phone,
            isActive = u.IsActive,
            roles = u.UserRoles.Select(ur => ur.Role.RoleName).ToArray(),
            createdAt = u.CreatedAt,
            lastLoginAt = u.LastLoginAt
        }).ToListAsync();
        await AuditListReadAsync("User", rows.Count);
        return Ok(rows);
    }

    [HttpPost("users/{id:int}/active")]
    public async Task<IActionResult> SetUserActive(int id, ActiveDto dto)
    {
        // Join a caller transaction when present (explicit-rollback tests / composed flows).
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync() : null;
        db.ChangeTracker.Clear();
        // N-06: on deactivation, touch the target row (same-value write) BEFORE
        // any read in this transaction, acquiring SQLite's write lock up front.
        // Concurrent deactivations then serialize instead of both counting the
        // same pre-change admin total in a deferred transaction.
        if (!dto.IsActive)
        {
            try
            {
                await db.Users.Where(u => u.UserID == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.UpdatedAt, u => u.UpdatedAt));
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
            {
                if (tx is not null) await tx.RollbackAsync();
                return Conflict(new { error = "عملية متزامنة؛ أعد المحاولة", code = "user_activation_conflict" });
            }
        }
        var user = await db.Users.Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.UserID == id);
        if (user is null) { if (tx is not null) await tx.RollbackAsync(); return NotFound(new { error = "المستخدم غير موجود" }); }
        if (!dto.IsActive && await UserActivation.GuardDeactivateAsync(db, Uid, user) is { } guardError)
        {
            if (tx is not null) await tx.RollbackAsync();
            return BadRequest(new { error = guardError });
        }
        var previousActive = user.IsActive;
        UserActivation.Apply(user, dto.IsActive);
        Audit.Record(dto.IsActive ? AuditActions.UserActivated : AuditActions.UserDeactivated,
            "User", user.UserID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["targetUserId"] = user.UserID,
                ["targetRole"] = user.UserRoles.OrderBy(ur => ur.RoleID).Select(ur => ur.Role.RoleName).FirstOrDefault() ?? "None",
                ["isActive"] = dto.IsActive,
                ["previousStatus"] = previousActive ? "Active" : "Inactive",
                ["newStatus"] = dto.IsActive ? "Active" : "Inactive",
            });
        try { await db.SaveChangesAsync(); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 } ||
            (ex is DbUpdateException dbe && DbErrors.IsTransientConflict(dbe)))
        {
            if (tx is not null) await tx.RollbackAsync();
            return Conflict(new { error = "عملية متزامنة؛ أعد المحاولة", code = "user_activation_conflict" });
        }
        if (tx is not null) await tx.CommitAsync();
        return Ok(new { id = user.UserID, isActive = user.IsActive });
    }

    // ---------- Receptionists ----------
    [HttpGet("receptionists")]
    public async Task<IActionResult> Receptionists()
    {
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await db.Receptionists.CountAsync());
        var rows = await db.Receptionists.AsNoTracking()
        .Include(r => r.User)
        .Include(r => r.ClinicReceptionists).ThenInclude(cr => cr.Clinic)
        .OrderBy(r => r.ReceptionistID).Skip(skip).Take(take)
        .Select(r => new
        {
            id = r.ReceptionistID,
            userId = r.UserID,
            fullName = r.User.FullName,
            email = r.User.Email,
            phone = r.User.Phone,
            isActive = r.IsActive && r.User.IsActive,
            clinics = r.ClinicReceptionists.Where(cr => cr.IsActive)
                .Select(cr => new { clinicId = cr.ClinicID, clinicName = cr.Clinic.Name }).ToList(),
            createdAt = r.CreatedAt
        }).ToListAsync();
        await AuditListReadAsync("Receptionist", rows.Count);
        return Ok(rows);
    }

    [HttpPost("receptionists")]
    public async Task<IActionResult> AddReceptionist(ReceptionistDto dto)
    {
        var email = IdentityNormalize.Email(dto.Email);
        var phone = IdentityNormalize.Phone(dto.Phone);
        if (phone is null) return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        // B-01: explicit password required; no demo/shared fallback ever.
        if (string.IsNullOrWhiteSpace(dto.Password))
            return BadRequest(new { error = "كلمة المرور مطلوبة", code = "password_required" });
        if (PasswordPolicy.Validate(dto.Password, email) is { } policyError)
            return BadRequest(new { error = "كلمة المرور ضعيفة أو شائعة", code = policyError });
        if (await db.Users.AnyAsync(u => u.NormalizedEmail == email || u.NormalizedPhone == phone))
            return Conflict(new { error = "البريد الإلكتروني أو رقم الهاتف مسجل بالفعل", code = "identity_conflict" });
        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.ClinicID == dto.ClinicID && c.IsActive);
        if (clinic is null) return BadRequest(new { error = "عيادة غير صالحة" });

        var user = new User
        {
            FullName = dto.FullName.Trim(), Email = email, Phone = phone,
            NormalizedEmail = email, NormalizedPhone = phone,
            SecurityStamp = AuthCookies.NewStamp(), MustChangePassword = true
        };
        user.PasswordHash = new PasswordHasher<User>().HashPassword(user, dto.Password!);
        user.UserRoles.Add(new UserRole { RoleID = Lookup.RoleReceptionist });
        var receptionist = new Receptionist { User = user };
        receptionist.ClinicReceptionists.Add(new ClinicReceptionist { ClinicID = dto.ClinicID });
        // Two saves inside one transaction: first obtains the generated ID, second writes the audit
        // row; a failed audit insert rolls the receptionist+user back.
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Receptionists.Add(receptionist);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync();
            db.ChangeTracker.Clear();
            return Conflict(new { error = "البريد الإلكتروني أو رقم الهاتف مسجل بالفعل", code = "identity_conflict" });
        }
        Audit.Record(AuditActions.ReceptionistCreated, "Receptionist", receptionist.ReceptionistID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["targetUserId"] = user.UserID,
                ["targetRole"] = "Receptionist",
                ["clinicId"] = dto.ClinicID,
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new
        {
            id = receptionist.ReceptionistID,
            userId = user.UserID,
            fullName = user.FullName,
            email = user.Email,
            clinicId = clinic.ClinicID,
            clinicName = clinic.Name
        });
    }

    [HttpPost("receptionists/{id:int}/active")]
    public async Task<IActionResult> SetReceptionistActive(int id, ActiveDto dto)
    {
        var r = await db.Receptionists.Include(x => x.User).FirstOrDefaultAsync(x => x.ReceptionistID == id);
        if (r is null) return NotFound(new { error = "موظف الاستقبال غير موجود" });
        // B-10: role toggle only; account activation is SetUserActive's job.
        r.IsActive = dto.IsActive;
        r.UpdatedAt = DateTime.UtcNow;
        Audit.Record(dto.IsActive ? AuditActions.ReceptionistActivated : AuditActions.ReceptionistDeactivated,
            "Receptionist", r.ReceptionistID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["targetUserId"] = r.UserID,
                ["targetRole"] = "Receptionist",
                ["isActive"] = dto.IsActive,
            });
        await db.SaveChangesAsync();
        return Ok(new { id = r.ReceptionistID, isActive = r.IsActive && r.User.IsActive, userIsActive = r.User.IsActive });
    }

    // ---------- Doctors & assignments ----------
    [HttpGet("doctors")]
    public async Task<IActionResult> Doctors()
    {
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await db.Doctors.CountAsync());
        var rows = await db.Doctors.AsNoTracking()
        .Include(d => d.User).Include(d => d.Specialization)
        .OrderBy(d => d.DoctorID).Skip(skip).Take(take)
        .Select(d => new
        {
            doctorId = d.DoctorID,
            userId = d.UserID,
            fullName = d.User.FullName,
            email = d.User.Email,
            phone = d.User.Phone,
            specializationId = d.SpecializationID,
            specialty = d.Specialization.Name,
            subtitle = d.Subtitle,
            isActive = d.IsActive && d.User.IsActive
        }).ToListAsync();
        await AuditListReadAsync("Doctor", rows.Count);
        return Ok(rows);
    }

    [HttpPost("doctors/{id:int}/active")]
    public async Task<IActionResult> SetDoctorActive(int id, ActiveDto dto)
    {
        var d = await db.Doctors.Include(x => x.User).FirstOrDefaultAsync(x => x.DoctorID == id);
        if (d is null) return NotFound(new { error = "الطبيب غير موجود" });
        d.IsActive = dto.IsActive;
        d.UpdatedAt = DateTime.UtcNow;
        Audit.Record(dto.IsActive ? AuditActions.DoctorActivated : AuditActions.DoctorDeactivated,
            "Doctor", d.DoctorID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["targetUserId"] = d.UserID,
                ["targetRole"] = "Doctor",
                ["isActive"] = dto.IsActive,
            });
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { doctorId = d.DoctorID, isActive = d.IsActive && d.User.IsActive, userIsActive = d.User.IsActive, sync });
    }

    [HttpGet("assignments")]
    public async Task<IActionResult> Assignments()
    {
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await db.DoctorClinics.CountAsync());
        var rows = await db.DoctorClinics.AsNoTracking()
        .Include(dc => dc.Doctor).ThenInclude(d => d.User)
        .Include(dc => dc.Clinic)
        .OrderBy(dc => dc.DoctorID).ThenBy(dc => dc.ClinicID).Skip(skip).Take(take)
        .Select(dc => new
        {
            doctorId = dc.DoctorID,
            doctorName = dc.Doctor.User.FullName,
            doctorActive = dc.Doctor.IsActive && dc.Doctor.User.IsActive,
            clinicId = dc.ClinicID,
            clinicName = dc.Clinic.Name,
            clinicActive = dc.Clinic.IsActive,
            price = dc.ConsultationPrice,
            durationMinutes = dc.ConsultationDurationMinutes,
            maxPatientsPerDay = dc.MaxPatientsPerDay,
            isActive = dc.IsActive
        }).ToListAsync();
        return Ok(rows);
    }

    [HttpPost("assignments/{doctorId:int}/{clinicId:int}/active")]
    public async Task<IActionResult> SetAssignmentActive(int doctorId, int clinicId, ActiveDto dto)
    {
        var dc = await db.DoctorClinics.FirstOrDefaultAsync(x => x.DoctorID == doctorId && x.ClinicID == clinicId);
        if (dc is null) return NotFound(new { error = "الارتباط غير موجود" });
        dc.IsActive = dto.IsActive;
        dc.UpdatedAt = DateTime.UtcNow;
        Audit.Record(dto.IsActive ? AuditActions.AssignmentActivated : AuditActions.AssignmentDeactivated,
            "DoctorClinic", $"{doctorId}:{clinicId}", AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctorId,
                ["clinicId"] = clinicId,
                ["isActive"] = dto.IsActive,
            });
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        if (dto.IsActive) await SchedulingService.EnsureDefaultSchedulesAsync(db, dc);
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { doctorId, clinicId, isActive = dc.IsActive, sync });
    }

    // ---------- Reviews moderation ----------
    [HttpGet("reviews")]
    public async Task<IActionResult> Reviews()
    {
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await db.Reviews.CountAsync());
        var rows = await db.Reviews.AsNoTracking()
        .Include(r => r.Appointment).ThenInclude(a => a.Patient)
        .Include(r => r.Appointment).ThenInclude(a => a.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
        .Include(r => r.Appointment).ThenInclude(a => a.DoctorClinic).ThenInclude(dc => dc.Clinic)
        .OrderByDescending(r => r.ReviewID).Skip(skip).Take(take)
        .Select(r => new
        {
            reviewId = r.ReviewID,
            appointmentId = r.AppointmentID,
            rating = (int)r.Rating,
            comment = r.Comment,
            isVisible = r.IsVisible,
            createdAt = r.CreatedAt,
            patientName = r.Appointment.Patient.FullName,
            doctorName = r.Appointment.DoctorClinic.Doctor.User.FullName,
            clinicName = r.Appointment.DoctorClinic.Clinic.Name,
            date = r.Appointment.AppointmentDate
        }).ToListAsync();
        await AuditListReadAsync("Review", rows.Count);
        return Ok(rows);
    }

    [HttpPost("reviews/{id:int}/visibility")]
    public async Task<IActionResult> SetReviewVisibility(int id, ReviewVisibilityDto dto)
    {
        var r = await db.Reviews.FirstOrDefaultAsync(x => x.ReviewID == id);
        if (r is null) return NotFound(new { error = "التقييم غير موجود" });
        var wasVisible = r.IsVisible;
        r.IsVisible = dto.IsVisible;
        r.UpdatedAt = DateTime.UtcNow;
        Audit.Record(AuditActions.ReviewVisibilityChanged, "Review", r.ReviewID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["isVisible"] = dto.IsVisible,
                ["previousStatus"] = wasVisible ? "Visible" : "Hidden",
                ["newStatus"] = dto.IsVisible ? "Visible" : "Hidden",
            });
        await db.SaveChangesAsync();
        return Ok(new { reviewId = r.ReviewID, isVisible = r.IsVisible });
    }

    // ---------- Contact inbox ----------
    [HttpGet("contact-messages")]
    public async Task<IActionResult> ContactMessages()
    {
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await db.ContactMessages.CountAsync());
        var rows = await db.ContactMessages.AsNoTracking()
        .OrderByDescending(m => m.ContactMessageID).Skip(skip).Take(take)
        .Select(m => new
        {
            id = m.ContactMessageID,
            fullName = m.FullName,
            email = m.Email,
            phone = m.Phone,
            subject = m.Subject,
            message = m.Message,
            isRead = m.IsRead,
            createdAt = m.CreatedAt
        }).ToListAsync();
        await AuditListReadAsync("ContactMessage", rows.Count);
        return Ok(rows);
    }

    [HttpPost("contact-messages/{id:int}/read")]
    public async Task<IActionResult> MarkContactRead(int id)
    {
        var m = await db.ContactMessages.FirstOrDefaultAsync(x => x.ContactMessageID == id);
        if (m is null) return NotFound(new { error = "الرسالة غير موجودة" });
        m.IsRead = true;
        Audit.Record(AuditActions.ContactMessageRead, "ContactMessage", m.ContactMessageID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["entityId"] = m.ContactMessageID });
        await db.SaveChangesAsync();
        return Ok(new { id = m.ContactMessageID, isRead = true });
    }
}
