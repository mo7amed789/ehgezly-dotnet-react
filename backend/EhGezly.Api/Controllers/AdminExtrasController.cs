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

    // ---------- Users ----------
    [HttpGet("users")]
    public async Task<IActionResult> Users() => Ok(await db.Users
        .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
        .OrderBy(u => u.UserID)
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
        }).ToListAsync());

    [HttpPost("users/{id:int}/active")]
    public async Task<IActionResult> SetUserActive(int id, ActiveDto dto)
    {
        var user = await db.Users.Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.UserID == id);
        if (user is null) return NotFound(new { error = "المستخدم غير موجود" });
        if (id == Uid && !dto.IsActive)
            return BadRequest(new { error = "لا يمكنك تعطيل حسابك الحالي" });
        if (!dto.IsActive && user.UserRoles.Any(ur => ur.Role.RoleName == "PlatformAdmin"))
        {
            var activeAdmins = await db.Users.CountAsync(u => u.IsActive
                && u.UserRoles.Any(ur => ur.Role.RoleName == "PlatformAdmin"));
            if (activeAdmins <= 1)
                return BadRequest(new { error = "يجب أن يبقى مدير منصة نشط واحد على الأقل" });
        }
        var previousActive = user.IsActive;
        user.IsActive = dto.IsActive;
        user.UpdatedAt = DateTime.UtcNow;
        // Admin state change + audit entry commit in the same SaveChanges (atomic).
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
        await db.SaveChangesAsync();
        return Ok(new { id = user.UserID, isActive = user.IsActive });
    }

    // ---------- Receptionists ----------
    [HttpGet("receptionists")]
    public async Task<IActionResult> Receptionists() => Ok(await db.Receptionists
        .Include(r => r.User)
        .Include(r => r.ClinicReceptionists).ThenInclude(cr => cr.Clinic)
        .OrderBy(r => r.ReceptionistID)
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
        }).ToListAsync());

    [HttpPost("receptionists")]
    public async Task<IActionResult> AddReceptionist(ReceptionistDto dto)
    {
        var email = dto.Email.Trim().ToLowerInvariant();
        var phone = dto.Phone.Trim();
        if (await db.Users.AnyAsync(u => u.Email == email))
            return Conflict(new { error = "البريد الإلكتروني مسجل بالفعل" });
        if (await db.Users.AnyAsync(u => u.Phone == phone))
            return Conflict(new { error = "رقم الهاتف مسجل بالفعل" });
        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.ClinicID == dto.ClinicID && c.IsActive);
        if (clinic is null) return BadRequest(new { error = "عيادة غير صالحة" });

        var user = new User { FullName = dto.FullName.Trim(), Email = email, Phone = phone };
        user.PasswordHash = new PasswordHasher<User>()
            .HashPassword(user, string.IsNullOrWhiteSpace(dto.Password) ? Seed.DemoPassword : dto.Password!);
        user.UserRoles.Add(new UserRole { RoleID = Lookup.RoleReceptionist });
        var receptionist = new Receptionist { User = user };
        receptionist.ClinicReceptionists.Add(new ClinicReceptionist { ClinicID = dto.ClinicID });
        // Two saves inside one transaction: first obtains the generated ID, second writes the audit
        // row; a failed audit insert rolls the receptionist+user back.
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Receptionists.Add(receptionist);
        await db.SaveChangesAsync();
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
        r.IsActive = dto.IsActive;
        r.User.IsActive = dto.IsActive;
        r.UpdatedAt = DateTime.UtcNow;
        r.User.UpdatedAt = DateTime.UtcNow;
        Audit.Record(dto.IsActive ? AuditActions.ReceptionistActivated : AuditActions.ReceptionistDeactivated,
            "Receptionist", r.ReceptionistID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["targetUserId"] = r.UserID,
                ["targetRole"] = "Receptionist",
                ["isActive"] = dto.IsActive,
            });
        await db.SaveChangesAsync();
        return Ok(new { id = r.ReceptionistID, isActive = r.IsActive });
    }

    // ---------- Doctors & assignments ----------
    [HttpGet("doctors")]
    public async Task<IActionResult> Doctors() => Ok(await db.Doctors
        .Include(d => d.User).Include(d => d.Specialization)
        .OrderBy(d => d.DoctorID)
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
        }).ToListAsync());

    [HttpPost("doctors/{id:int}/active")]
    public async Task<IActionResult> SetDoctorActive(int id, ActiveDto dto)
    {
        var d = await db.Doctors.Include(x => x.User).FirstOrDefaultAsync(x => x.DoctorID == id);
        if (d is null) return NotFound(new { error = "الطبيب غير موجود" });
        d.IsActive = dto.IsActive;
        d.User.IsActive = dto.IsActive;
        d.UpdatedAt = DateTime.UtcNow;
        d.User.UpdatedAt = DateTime.UtcNow;
        Audit.Record(dto.IsActive ? AuditActions.DoctorActivated : AuditActions.DoctorDeactivated,
            "Doctor", d.DoctorID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["targetUserId"] = d.UserID,
                ["targetRole"] = "Doctor",
                ["isActive"] = dto.IsActive,
            });
        await db.SaveChangesAsync();
        var sync = await SchedulingService.SyncSessionsAsync(db);
        return Ok(new { doctorId = d.DoctorID, isActive = d.IsActive, sync });
    }

    [HttpGet("assignments")]
    public async Task<IActionResult> Assignments() => Ok(await db.DoctorClinics
        .Include(dc => dc.Doctor).ThenInclude(d => d.User)
        .Include(dc => dc.Clinic)
        .OrderBy(dc => dc.DoctorID).ThenBy(dc => dc.ClinicID)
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
        }).ToListAsync());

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
        await db.SaveChangesAsync();
        if (dto.IsActive) await SchedulingService.EnsureDefaultSchedulesAsync(db, dc);
        var sync = await SchedulingService.SyncSessionsAsync(db);
        return Ok(new { doctorId, clinicId, isActive = dc.IsActive, sync });
    }

    // ---------- Reviews moderation ----------
    [HttpGet("reviews")]
    public async Task<IActionResult> Reviews() => Ok(await db.Reviews
        .Include(r => r.Appointment).ThenInclude(a => a.Patient)
        .Include(r => r.Appointment).ThenInclude(a => a.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
        .Include(r => r.Appointment).ThenInclude(a => a.DoctorClinic).ThenInclude(dc => dc.Clinic)
        .OrderByDescending(r => r.ReviewID)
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
        }).ToListAsync());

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
    public async Task<IActionResult> ContactMessages() => Ok(await db.ContactMessages
        .OrderByDescending(m => m.ContactMessageID).Take(200)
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
        }).ToListAsync());

    [HttpPost("contact-messages/{id:int}/read")]
    public async Task<IActionResult> MarkContactRead(int id)
    {
        var m = await db.ContactMessages.FirstOrDefaultAsync(x => x.ContactMessageID == id);
        if (m is null) return NotFound(new { error = "الرسالة غير موجودة" });
        m.IsRead = true;
        await db.SaveChangesAsync();
        return Ok(new { id = m.ContactMessageID, isRead = true });
    }
}
