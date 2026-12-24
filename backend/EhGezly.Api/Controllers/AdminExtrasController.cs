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
        // Deactivation also kills any live manual reset link for the account.
        if (!dto.IsActive)
            await PasswordResetLinks.RevokeAllAsync(db, user.UserID, DateTime.UtcNow);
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


    // ---------- Manual password-reset links (secret, one-time) ----------
    // There is no email sending: the admin generates a link for any non-admin
    // account (never for themselves or another admin) and hands it over
    // personally. Only the token hash is stored; the raw link is returned
    // exactly once. A new link revokes older live ones for the same user.
    [HttpPost("users/{id:int}/password-reset-link")]
    public async Task<IActionResult> CreatePasswordResetLink(int id)
    {
        if (id == Uid)
            return BadRequest(new { error = "لا يمكنك إنشاء رابط إعادة تعيين لنفسك؛ غيّر كلمة المرور من حسابك", code = "reset_link_self_forbidden" });
        var target = await db.Users.AsNoTracking()
            .Include(u => u.UserRoles)
            .FirstOrDefaultAsync(u => u.UserID == id);
        if (target is null) return NotFound(new { error = "المستخدم غير موجود", code = "user_not_found" });
        if (target.UserRoles.Any(ur => ur.RoleID == Lookup.RoleAdmin))
            return StatusCode(StatusCodes.Status403Forbidden,
                new { error = "لا يمكن إنشاء رابط إعادة تعيين لحساب مدير آخر", code = "reset_link_admin_forbidden" });
        if (!target.IsActive)
            return Conflict(new { error = "الحساب غير مفعّل؛ فعّله أولًا قبل إنشاء رابط إعادة التعيين", code = "user_inactive" });
        var now = DateTime.UtcNow;
        var (link, token) = await PasswordResetLinks.CreateAsync(db, id, Uid, now);
        Audit.Record(AuditActions.PasswordResetLinkCreated, "User", id.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?> { ["targetUserId"] = id, ["method"] = "admin_link" });
        await db.SaveChangesAsync();
        return Ok(new { resetPath = $"/#resetPassword={token}", expiresAtUtc = link.ExpiresAtUtc });
    }

    // ---------- Doctor invite links (secret, one-time) ----------
    // The admin generates a link and sends it to the doctor personally; the
    // doctor creates their own account from it. There is no public doctor
    // self-signup. Only the token hash is stored; the raw link is returned
    // exactly once, at generation/regeneration time.
    private object InviteRow(Models.DoctorInvite i, DateTime now) => new
    {
        id = i.DoctorInviteID,
        invitedEmail = i.InvitedEmail,
        invitedName = i.InvitedName,
        status = DoctorInvites.StatusOf(i, now),
        expiresAtUtc = i.ExpiresAtUtc,
        usedAtUtc = i.UsedAtUtc,
        usedByDoctorId = i.UsedByDoctorID,
        revokedAtUtc = i.RevokedAtUtc,
        createdAtUtc = i.CreatedAtUtc
    };

    private async Task<(Models.DoctorInvite invite, string token)> CreateInviteAsync(
        string? email, string? name, int expiresInDays)
    {
        var token = DoctorInvites.NewToken();
        var invite = new Models.DoctorInvite
        {
            TokenHash = DoctorInvites.Hash(token),
            InvitedEmail = string.IsNullOrWhiteSpace(email) ? null : IdentityNormalize.Email(email),
            InvitedName = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            ExpiresAtUtc = DateTime.UtcNow.AddDays(Math.Clamp(expiresInDays, 1, 30)),
            CreatedByUserID = Uid,
            CreatedAtUtc = DateTime.UtcNow
        };
        // One live invite per invited email: a new link kills older ones.
        if (invite.InvitedEmail is not null)
            await db.DoctorInvites.Where(i => i.InvitedEmail == invite.InvitedEmail &&
                    i.UsedAtUtc == null && i.RevokedAtUtc == null)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.RevokedAtUtc, DateTime.UtcNow));
        db.DoctorInvites.Add(invite);
        await db.SaveChangesAsync();
        Audit.Record(AuditActions.DoctorInviteCreated, "DoctorInvite",
            invite.DoctorInviteID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["inviteId"] = invite.DoctorInviteID,
                ["boundToEmail"] = invite.InvitedEmail is not null,
                ["expiresInDays"] = Math.Clamp(expiresInDays, 1, 30)
            });
        await db.SaveChangesAsync();
        return (invite, token);
    }

    [HttpGet("doctor-invites")]
    public async Task<IActionResult> DoctorInvitesList()
    {
        var now = DateTime.UtcNow;
        var rows = await db.DoctorInvites.AsNoTracking()
            .OrderByDescending(i => i.CreatedAtUtc).ThenByDescending(i => i.DoctorInviteID)
            .Take(200).ToListAsync();
        return Ok(rows.Select(i => InviteRow(i, now)));
    }

    [HttpPost("doctor-invites")]
    public async Task<IActionResult> CreateDoctorInvite(CreateDoctorInviteDto dto)
    {
        var (invite, token) = await CreateInviteAsync(dto.Email, dto.Name, dto.ExpiresInDays);
        return StatusCode(StatusCodes.Status201Created, new
        {
            invite = InviteRow(invite, DateTime.UtcNow),
            token,
            linkPath = $"/#doctorInvite={token}"
        });
    }

    [HttpPost("doctor-invites/{id:int}/revoke")]
    public async Task<IActionResult> RevokeDoctorInvite(int id)
    {
        var invite = await db.DoctorInvites.FirstOrDefaultAsync(i => i.DoctorInviteID == id);
        if (invite is null) return NotFound(new { error = "الدعوة غير موجودة" });
        if (invite.UsedAtUtc is not null)
            return Conflict(new { error = "هذه الدعوة استُخدمت بالفعل", code = "invite_used" });
        if (invite.RevokedAtUtc is null)
        {
            invite.RevokedAtUtc = DateTime.UtcNow;
            Audit.Record(AuditActions.DoctorInviteRevoked, "DoctorInvite",
                invite.DoctorInviteID.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?> { ["inviteId"] = invite.DoctorInviteID });
            await db.SaveChangesAsync();
        }
        return Ok(InviteRow(invite, DateTime.UtcNow));
    }

    [HttpPost("doctor-invites/{id:int}/regenerate")]
    public async Task<IActionResult> RegenerateDoctorInvite(int id)
    {
        var old = await db.DoctorInvites.FirstOrDefaultAsync(i => i.DoctorInviteID == id);
        if (old is null) return NotFound(new { error = "الدعوة غير موجودة" });
        if (old.UsedAtUtc is not null)
            return Conflict(new { error = "هذه الدعوة استُخدمت بالفعل", code = "invite_used" });
        if (old.RevokedAtUtc is null)
        {
            old.RevokedAtUtc = DateTime.UtcNow;
            Audit.Record(AuditActions.DoctorInviteRevoked, "DoctorInvite",
                old.DoctorInviteID.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?> { ["inviteId"] = old.DoctorInviteID, ["regenerated"] = true });
            await db.SaveChangesAsync();
        }
        var days = Math.Clamp((int)Math.Ceiling((old.ExpiresAtUtc - old.CreatedAtUtc).TotalDays), 1, 30);
        var (invite, token) = await CreateInviteAsync(old.InvitedEmail, old.InvitedName, days);
        return StatusCode(StatusCodes.Status201Created, new
        {
            invite = InviteRow(invite, DateTime.UtcNow),
            token,
            linkPath = $"/#doctorInvite={token}"
        });
    }


    // ---------- Doctor self-signup applications (legacy pending) ----------
    [HttpGet("doctor-applications")]
    public async Task<IActionResult> DoctorApplications([FromQuery] string? status = null,
        [FromQuery] string? q = null)
    {
        var wanted = string.IsNullOrWhiteSpace(status)
            ? DoctorApprovalStatuses.PendingApproval : status.Trim();
        if (wanted is not (DoctorApprovalStatuses.PendingApproval or
                DoctorApprovalStatuses.Approved or DoctorApprovalStatuses.Rejected))
            return BadRequest(new { error = "حالة طلب غير صالحة", code = "invalid_status" });
        var query = db.Doctors.AsNoTracking()
            .Include(d => d.User).Include(d => d.Specialization)
            .Where(d => d.ApprovalStatus == wanted);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(d => d.User.FullName.Contains(term) ||
                d.User.Email.Contains(term) || d.User.Phone.Contains(term) ||
                (d.LicenseNumber != null && d.LicenseNumber.Contains(term)));
        }
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await query.CountAsync());
        var rows = await query.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.DoctorID)
            .Skip(skip).Take(take)
            .Select(d => new
            {
                doctorId = d.DoctorID, userId = d.UserID,
                fullName = d.User.FullName, email = d.User.Email, phone = d.User.Phone,
                specializationId = d.SpecializationID, specialty = d.Specialization.Name,
                licenseNumber = d.LicenseNumber, bio = d.Bio,
                experienceYears = d.ExperienceYears,
                approvalStatus = d.ApprovalStatus, rejectionReason = d.RejectionReason,
                requestedClinicId = d.RequestedClinicID,
                requestedClinicName = d.RequestedClinicName ??
                    db.Clinics.Where(c => c.ClinicID == d.RequestedClinicID)
                        .Select(c => c.Name).FirstOrDefault(),
                requestedClinicAddress = d.RequestedClinicAddress,
                requestsNewClinic = d.RequestedClinicName != null,
                createdAt = d.CreatedAt, reviewedAtUtc = d.ReviewedAtUtc
            }).ToListAsync();
        await AuditListReadAsync("DoctorApplication", rows.Count);
        return Ok(rows);
    }

    [HttpPost("doctor-applications/{id:int}/approve")]
    public async Task<IActionResult> ApproveDoctorApplication(int id, ApproveDoctorDto dto)
    {
        if (!ClinicCoordinates.IsValid(dto.Latitude, dto.Longitude))
            return BadRequest(new { error = ClinicCoordinates.ErrorMessage, code = ClinicCoordinates.ErrorCode });
        if (ClinicPhotos.ValidateSet(dto.Photos) is { } photoError)
            return BadRequest(new { error = photoError.Error, code = photoError.Code });
        await using var tx = await db.Database.BeginTransactionAsync();
        var doctor = await db.Doctors.Include(d => d.User).Include(d => d.DoctorClinics)
            .FirstOrDefaultAsync(d => d.DoctorID == id);
        if (doctor is null) { await tx.RollbackAsync(); return NotFound(new { error = "الطلب غير موجود" }); }
        if (doctor.ApprovalStatus != DoctorApprovalStatuses.PendingApproval)
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "تم البت في هذا الطلب بالفعل", code = "already_reviewed" });
        }
        // Linking a clinic at approval is an optional shortcut only. By
        // default the doctor adds their own clinic from their portal after
        // activation, so approval never forces the admin to create one.
        Clinic? clinic = null;
        DoctorClinic? assignment = null;
        if (dto.LinkClinic)
        {
            var clinicId = dto.ClinicID ?? doctor.RequestedClinicID;
            if (clinicId is { } cid)
            {
                clinic = await db.Clinics.FirstOrDefaultAsync(c => c.ClinicID == cid && c.IsActive);
                if (clinic is null)
                {
                    await tx.RollbackAsync();
                    return BadRequest(new { error = "عيادة غير صالحة أو غير مفعّلة", code = "invalid_clinic" });
                }
            }
            else if (!string.IsNullOrWhiteSpace(doctor.RequestedClinicName) &&
                     !string.IsNullOrWhiteSpace(doctor.RequestedClinicAddress))
            {
                clinic = new Clinic
                {
                    Name = doctor.RequestedClinicName.Trim(),
                    Address = doctor.RequestedClinicAddress.Trim(),
                    Phone = null, Email = null, // never publish personal contact
                    // Pin from the approval form; an existing clinic's pin is
                    // never overwritten through approval.
                    Latitude = dto.Latitude, Longitude = dto.Longitude,
                    CreatedByDoctorID = doctor.DoctorID
                };
                db.Clinics.Add(clinic);
                await db.SaveChangesAsync();
                if (dto.Photos is { Count: > 0 })
                    ClinicPhotos.AddSet(db, clinic.ClinicID, dto.Photos);
                Audit.Record(AuditActions.ClinicCreated, "Clinic", clinic.ClinicID.ToString(),
                    AuditOutcomes.Success,
                    new Dictionary<string, object?> { ["clinicId"] = clinic.ClinicID, ["doctorId"] = doctor.DoctorID });
            }
            else
            {
                await tx.RollbackAsync();
                return BadRequest(new { error = "اختر عيادة للربط أو عطّل خيار الربط ليضيف الطبيب عيادته بنفسه", code = "clinic_required" });
            }
            assignment = doctor.DoctorClinics.FirstOrDefault(dc => dc.ClinicID == clinic.ClinicID);
            if (assignment is null)
            {
                assignment = new DoctorClinic { DoctorID = doctor.DoctorID, ClinicID = clinic.ClinicID };
                db.DoctorClinics.Add(assignment);
            }
            assignment.ConsultationPrice = dto.Price;
            assignment.ConsultationDurationMinutes = dto.DurationMinutes;
            assignment.MaxPatientsPerDay = dto.MaxPatientsPerDay;
            assignment.IsActive = true;
            assignment.UpdatedAt = DateTime.UtcNow;
        }
        doctor.ApprovalStatus = DoctorApprovalStatuses.Approved;
        doctor.RejectionReason = null;
        doctor.ReviewedAtUtc = DateTime.UtcNow;
        doctor.ReviewedByUserID = Uid;
        doctor.IsActive = true;
        doctor.UpdatedAt = DateTime.UtcNow;
        doctor.User.IsActive = true;
        doctor.User.SecurityStamp = AuthCookies.NewStamp();
        doctor.User.UpdatedAt = DateTime.UtcNow;
        Audit.Record(AuditActions.DoctorApplicationApproved, "Doctor", doctor.DoctorID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctor.DoctorID, ["targetUserId"] = doctor.UserID,
                ["targetRole"] = "Doctor", ["clinicId"] = clinic?.ClinicID,
                ["approvalStatus"] = DoctorApprovalStatuses.Approved,
                ["price"] = dto.LinkClinic ? dto.Price : null,
                ["durationMinutes"] = dto.LinkClinic ? dto.DurationMinutes : null
            });
        Mapping.Notify(db, doctor.UserID, "تمت الموافقة على طلب انضمامك",
            clinic is not null
                ? $"أهلًا بك في احجزلي. تم تفعيل حسابك وربطك بعيادة {clinic.Name}، ويمكنك الآن تسجيل الدخول إلى بوابة الطبيب."
                : "أهلًا بك في احجزلي. تم تفعيل حسابك؛ سجّل الدخول إلى بوابة الطبيب وأضف عيادتك بنفسك من «عياداتي» لتظهر للمرضى وتصبح قابلًا للحجز.",
            eventKey: $"doctor-application-approved:{doctor.DoctorID}");
        await db.SaveChangesAsync();
        object? sync = null;
        if (assignment is not null)
        {
            // Same default schedule admin-created doctors get, so the linked
            // doctor is bookable; otherwise the portal banners "add your clinic".
            await SchedulingService.EnsureDefaultSchedulesAsync(db, assignment);
            sync = await SchedulingService.SyncSessionsAsync(db);
        }
        await tx.CommitAsync();
        return Ok(new
        {
            doctorId = doctor.DoctorID, approvalStatus = doctor.ApprovalStatus,
            clinicId = clinic?.ClinicID, clinicName = clinic?.Name,
            latitude = clinic?.Latitude, longitude = clinic?.Longitude,
            photos = clinic is null ? new List<object>()
                : await ClinicPhotos.ListAsync(db, clinic.ClinicID),
            sync
        });
    }

    [HttpPost("doctor-applications/{id:int}/reject")]
    public async Task<IActionResult> RejectDoctorApplication(int id, RejectDoctorDto dto)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var doctor = await db.Doctors.Include(d => d.User)
            .FirstOrDefaultAsync(d => d.DoctorID == id);
        if (doctor is null) { await tx.RollbackAsync(); return NotFound(new { error = "الطلب غير موجود" }); }
        if (doctor.ApprovalStatus != DoctorApprovalStatuses.PendingApproval)
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "تم البت في هذا الطلب بالفعل", code = "already_reviewed" });
        }
        doctor.ApprovalStatus = DoctorApprovalStatuses.Rejected;
        doctor.RejectionReason = dto.Reason.Trim();
        doctor.ReviewedAtUtc = DateTime.UtcNow;
        doctor.ReviewedByUserID = Uid;
        doctor.IsActive = false;
        doctor.UpdatedAt = DateTime.UtcNow;
        doctor.User.IsActive = false;
        doctor.User.SecurityStamp = AuthCookies.NewStamp();
        doctor.User.UpdatedAt = DateTime.UtcNow;
        Audit.Record(AuditActions.DoctorApplicationRejected, "Doctor", doctor.DoctorID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctor.DoctorID, ["targetUserId"] = doctor.UserID,
                ["targetRole"] = "Doctor",
                ["approvalStatus"] = DoctorApprovalStatuses.Rejected
            });
        Mapping.Notify(db, doctor.UserID, "قرار طلب انضمامك كطبيب",
            $"نأسف، لم تتم الموافقة على طلب انضمامك. السبب: {doctor.RejectionReason}",
            eventKey: $"doctor-application-rejected:{doctor.DoctorID}");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { doctorId = doctor.DoctorID, approvalStatus = doctor.ApprovalStatus });
    }

    [HttpPost("doctors/{id:int}/active")]
    public async Task<IActionResult> SetDoctorActive(int id, ActiveDto dto)
    {
        var d = await db.Doctors.Include(x => x.User).FirstOrDefaultAsync(x => x.DoctorID == id);
        if (d is null) return NotFound(new { error = "الطبيب غير موجود" });
        if (dto.IsActive && d.ApprovalStatus != DoctorApprovalStatuses.Approved)
            return Conflict(new { error = "لا يمكن تفعيل طبيب قبل الموافقة على طلب انضمامه", code = "doctor_not_approved" });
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

    // ---------- Clinics (list / update / activate) ----------
    // Admin list includes inactive clinics (public list is active-only, so a deactivated
    // clinic would otherwise vanish from the admin page and could never be reactivated).
    [HttpGet("clinics")]
    public async Task<IActionResult> Clinics()
    {
        var (skip, take) = Pagination.From(HttpContext);
        Pagination.SetTotal(HttpContext, await db.Clinics.CountAsync());
        var clinics = await db.Clinics.AsNoTracking().OrderBy(c => c.Name).Skip(skip).Take(take)
            .ToListAsync();
        var clinicIds = clinics.Select(c => c.ClinicID).ToList();
        var photos = (await db.ClinicPhotos.AsNoTracking()
                .Where(p => clinicIds.Contains(p.ClinicID))
                .OrderBy(p => p.SortOrder).ThenBy(p => p.ClinicPhotoID).ToListAsync())
            .GroupBy(p => p.ClinicID)
            .ToDictionary(g => g.Key, g => g.Select(ClinicPhotos.Payload).ToList());
        return Ok(clinics.Select(c => new
        {
            id = c.ClinicID, name = c.Name, address = c.Address,
            phone = c.Phone, email = c.Email, isActive = c.IsActive,
            latitude = c.Latitude, longitude = c.Longitude,
            photos = photos.GetValueOrDefault(c.ClinicID) ?? new List<object>()
        }));
    }

    [HttpPut("clinics/{id:int}")]
    public async Task<IActionResult> UpdateClinic(int id, ClinicDto dto)
    {
        if (!ClinicCoordinates.IsValid(dto.Latitude, dto.Longitude))
            return BadRequest(new { error = ClinicCoordinates.ErrorMessage, code = ClinicCoordinates.ErrorCode });
        // Photos sent with the edit replace the whole set atomically; validate
        // before any write so a bad photo leaves the clinic untouched.
        if (ClinicPhotos.ValidateSet(dto.Photos) is { } photoError)
            return BadRequest(new { error = photoError.Error, code = photoError.Code });
        if (!string.IsNullOrWhiteSpace(dto.Phone) && IdentityNormalize.Phone(dto.Phone) is null)
            return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.ClinicID == id);
        if (clinic is null) { await tx.RollbackAsync(); return NotFound(new { error = "العيادة غير موجودة" }); }
        var changed = new List<string>();
        var name = dto.Name.Trim();
        var address = dto.Address.Trim();
        var phone = string.IsNullOrWhiteSpace(dto.Phone) ? null : dto.Phone.Trim();
        var email = string.IsNullOrWhiteSpace(dto.Email) ? null : dto.Email.Trim().ToLowerInvariant();
        if (clinic.Name != name) changed.Add("name");
        if (clinic.Address != address) changed.Add("address");
        if (clinic.Phone != phone) changed.Add("phone");
        if (clinic.Email != email) changed.Add("email");
        if (clinic.Latitude != dto.Latitude || clinic.Longitude != dto.Longitude)
            changed.Add("coordinates");
        clinic.Name = name;
        clinic.Address = address;
        clinic.Phone = phone;
        clinic.Email = email;
        clinic.Latitude = dto.Latitude;
        clinic.Longitude = dto.Longitude;
        clinic.UpdatedAt = DateTime.UtcNow;
        if (dto.Photos is not null)
        {
            if (await ClinicPhotos.SetDiffersAsync(db, clinic.ClinicID, dto.Photos))
                changed.Add("photos");
            await ClinicPhotos.ReplaceSetAsync(db, clinic.ClinicID, dto.Photos);
        }
        Audit.Record(AuditActions.ClinicUpdated, "Clinic", clinic.ClinicID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["clinicId"] = clinic.ClinicID,
                ["changedFields"] = changed.Count == 0 ? "none" : string.Join(":", changed),
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new
        {
            id = clinic.ClinicID, name = clinic.Name, address = clinic.Address,
            phone = clinic.Phone, email = clinic.Email, isActive = clinic.IsActive,
            latitude = clinic.Latitude, longitude = clinic.Longitude,
            photos = await ClinicPhotos.ListAsync(db, clinic.ClinicID)
        });
    }

    [HttpPost("clinics/{id:int}/active")]
    public async Task<IActionResult> SetClinicActive(int id, ActiveDto dto)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.ClinicID == id);
        if (clinic is null) { await tx.RollbackAsync(); return NotFound(new { error = "العيادة غير موجودة" }); }
        clinic.IsActive = dto.IsActive;
        clinic.UpdatedAt = DateTime.UtcNow;
        Audit.Record(dto.IsActive ? AuditActions.ClinicActivated : AuditActions.ClinicDeactivated,
            "Clinic", clinic.ClinicID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?> { ["clinicId"] = clinic.ClinicID, ["isActive"] = dto.IsActive });
        await db.SaveChangesAsync();
        // Deactivation closes generated sessions to new bookings (existing bookings keep their
        // history); reactivation regenerates the rolling session window.
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new { id = clinic.ClinicID, isActive = clinic.IsActive, sync });
    }

    // ---------- Clinic location photos (admin, any clinic) ----------
    [HttpGet("clinics/{id:int}/photos")]
    public async Task<IActionResult> ClinicPhotosList(int id)
    {
        if (!await db.Clinics.AnyAsync(c => c.ClinicID == id))
            return NotFound(new { error = "العيادة غير موجودة" });
        return Ok(await ClinicPhotos.ListAsync(db, id));
    }

    [HttpPost("clinics/{id:int}/photos")]
    public async Task<IActionResult> AddClinicPhoto(int id, ClinicPhotoDto dto)
    {
        if (!await db.Clinics.AnyAsync(c => c.ClinicID == id))
            return NotFound(new { error = "العيادة غير موجودة" });
        var (status, body) = await ClinicPhotos.AddOneAsync(db, id, dto, photo =>
            Audit.Record(AuditActions.ClinicPhotoAdded, "ClinicPhoto",
                photo.ClinicPhotoID.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["clinicId"] = id, ["photoId"] = photo.ClinicPhotoID, ["photoKind"] = photo.Kind
                }));
        return StatusCode(status, body);
    }

    [HttpDelete("clinics/{id:int}/photos/{photoId:int}")]
    public async Task<IActionResult> DeleteClinicPhoto(int id, int photoId)
    {
        var (status, body) = await ClinicPhotos.DeleteOneAsync(db, id, photoId, photo =>
            Audit.Record(AuditActions.ClinicPhotoDeleted, "ClinicPhoto",
                photo.ClinicPhotoID.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["clinicId"] = id, ["photoId"] = photo.ClinicPhotoID, ["photoKind"] = photo.Kind
                }));
        return StatusCode(status, body);
    }

    [HttpPut("clinics/{id:int}/photos/order")]
    public async Task<IActionResult> ReorderClinicPhotos(int id, ClinicPhotoOrderDto dto)
    {
        if (!await db.Clinics.AnyAsync(c => c.ClinicID == id))
            return NotFound(new { error = "العيادة غير موجودة" });
        var (status, body) = await ClinicPhotos.ReorderAsync(db, id, dto.PhotoIds, () =>
            Audit.Record(AuditActions.ClinicPhotosReordered, "Clinic", id.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?> { ["clinicId"] = id }));
        return StatusCode(status, body);
    }

    // ---------- Doctor / receptionist / assignment updates ----------
    [HttpPut("doctors/{id:int}")]
    public async Task<IActionResult> UpdateDoctor(int id, UpdateDoctorDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.PhotoUrl) &&
            !SafeImageUrl.IsSafePublicHttps(dto.PhotoUrl.Trim()))
            return BadRequest(new
            {
                error = "رابط صورة الطبيب غير صالح: يلزم رابط https عام (بدون روابط داخلية أو ملفات svg/تنفيذية)",
                code = "invalid_photo_url"
            });
        string? phone = null;
        if (!string.IsNullOrWhiteSpace(dto.Phone))
        {
            phone = IdentityNormalize.Phone(dto.Phone);
            if (phone is null)
                return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        }
        DateOnly? practiceStart = null;
        if (!string.IsNullOrWhiteSpace(dto.PracticeStartDate))
        {
            if (!DateOnly.TryParseExact(dto.PracticeStartDate.Trim(), "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var parsed) ||
                parsed > CairoTime.Today)
                return BadRequest(new { error = "تاريخ بدء الممارسة غير صالح", code = "invalid_practice_start_date" });
            practiceStart = parsed;
        }
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var doctor = await db.Doctors.Include(d => d.User).Include(d => d.Specialization)
            .FirstOrDefaultAsync(d => d.DoctorID == id);
        if (doctor is null) { await tx.RollbackAsync(); return NotFound(new { error = "الطبيب غير موجود" }); }
        if (phone is not null && await db.Users.AnyAsync(u =>
                u.UserID != doctor.UserID && u.NormalizedPhone == phone))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "رقم الهاتف مسجل لحساب آخر", code = "identity_conflict" });
        }
        if (dto.SpecializationID is { } specId && specId != doctor.SpecializationID &&
            !await db.Specializations.AnyAsync(sp => sp.SpecializationID == specId && sp.IsActive))
        {
            await tx.RollbackAsync();
            return BadRequest(new { error = "تخصص غير صالح" });
        }
        var changed = new List<string>();
        if (!string.IsNullOrWhiteSpace(dto.FullName) && doctor.User.FullName != dto.FullName.Trim())
        { doctor.User.FullName = dto.FullName.Trim(); changed.Add("fullName"); }
        if (phone is not null && doctor.User.NormalizedPhone != phone)
        {
            doctor.User.Phone = phone;
            doctor.User.NormalizedPhone = phone;
            changed.Add("phone");
        }
        if (dto.SpecializationID is { } newSpec && doctor.SpecializationID != newSpec)
        { doctor.SpecializationID = newSpec; changed.Add("specializationId"); }
        if (dto.Subtitle is not null && doctor.Subtitle != dto.Subtitle.Trim())
        { doctor.Subtitle = string.IsNullOrWhiteSpace(dto.Subtitle) ? null : dto.Subtitle.Trim(); changed.Add("subtitle"); }
        if (dto.Achievement is not null && doctor.Achievement != dto.Achievement.Trim())
        { doctor.Achievement = string.IsNullOrWhiteSpace(dto.Achievement) ? null : dto.Achievement.Trim(); changed.Add("achievement"); }
        if (practiceStart is not null && doctor.PracticeStartDate != practiceStart)
        { doctor.PracticeStartDate = practiceStart; changed.Add("practiceStartDate"); }
        if (dto.PhotoUrl is not null && doctor.PhotoUrl != dto.PhotoUrl.Trim())
        {
            // Validated up front (before the transaction) with SafeImageUrl.
            var photo = string.IsNullOrWhiteSpace(dto.PhotoUrl) ? null : dto.PhotoUrl.Trim();
            doctor.PhotoUrl = photo; changed.Add("photoUrl");
        }
        doctor.UpdatedAt = DateTime.UtcNow;
        doctor.User.UpdatedAt = DateTime.UtcNow;
        Audit.Record(AuditActions.DoctorUpdated, "Doctor", doctor.DoctorID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctor.DoctorID,
                ["targetUserId"] = doctor.UserID,
                ["targetRole"] = "Doctor",
                ["changedFields"] = changed.Count == 0 ? "none" : string.Join(":", changed),
            });
        try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex) || DbErrors.IsTransientConflict(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "رقم الهاتف مسجل لحساب آخر", code = "identity_conflict" });
        }
        var specialty = await db.Specializations.Where(sp => sp.SpecializationID == doctor.SpecializationID)
            .Select(sp => sp.Name).FirstOrDefaultAsync();
        return Ok(new
        {
            doctorId = doctor.DoctorID, userId = doctor.UserID,
            fullName = doctor.User.FullName, email = doctor.User.Email, phone = doctor.User.Phone,
            specializationId = doctor.SpecializationID, specialty,
            subtitle = doctor.Subtitle, achievement = doctor.Achievement,
            practiceStartDate = doctor.PracticeStartDate?.ToString("yyyy-MM-dd"),
            photoUrl = doctor.PhotoUrl,
            isActive = doctor.IsActive && doctor.User.IsActive
        });
    }

    [HttpPut("receptionists/{id:int}")]
    public async Task<IActionResult> UpdateReceptionist(int id, UpdateReceptionistDto dto)
    {
        string? phone = null;
        if (!string.IsNullOrWhiteSpace(dto.Phone))
        {
            phone = IdentityNormalize.Phone(dto.Phone);
            if (phone is null)
                return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        }
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var receptionist = await db.Receptionists.Include(r => r.User)
            .Include(r => r.ClinicReceptionists).ThenInclude(cr => cr.Clinic)
            .FirstOrDefaultAsync(r => r.ReceptionistID == id);
        if (receptionist is null)
        { await tx.RollbackAsync(); return NotFound(new { error = "موظف الاستقبال غير موجود" }); }
        if (phone is not null && await db.Users.AnyAsync(u =>
                u.UserID != receptionist.UserID && u.NormalizedPhone == phone))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "رقم الهاتف مسجل لحساب آخر", code = "identity_conflict" });
        }
        Clinic? targetClinic = null;
        if (dto.ClinicID is { } clinicId)
        {
            targetClinic = await db.Clinics.FirstOrDefaultAsync(c => c.ClinicID == clinicId && c.IsActive);
            if (targetClinic is null)
            { await tx.RollbackAsync(); return BadRequest(new { error = "عيادة غير صالحة" }); }
        }
        var changed = new List<string>();
        if (!string.IsNullOrWhiteSpace(dto.FullName) && receptionist.User.FullName != dto.FullName.Trim())
        { receptionist.User.FullName = dto.FullName.Trim(); changed.Add("fullName"); }
        if (phone is not null && receptionist.User.NormalizedPhone != phone)
        {
            receptionist.User.Phone = phone;
            receptionist.User.NormalizedPhone = phone;
            changed.Add("phone");
        }
        if (targetClinic is not null)
        {
            var alreadySole = receptionist.ClinicReceptionists.Count(cr => cr.IsActive) == 1 &&
                receptionist.ClinicReceptionists.Any(cr => cr.IsActive && cr.ClinicID == targetClinic.ClinicID);
            if (!alreadySole)
            {
                foreach (var link in receptionist.ClinicReceptionists.Where(cr => cr.ClinicID != targetClinic.ClinicID))
                { link.IsActive = false; link.UpdatedAt = DateTime.UtcNow; }
                var existing = receptionist.ClinicReceptionists
                    .FirstOrDefault(cr => cr.ClinicID == targetClinic.ClinicID);
                if (existing is null)
                    db.ClinicReceptionists.Add(new ClinicReceptionist
                    {
                        ClinicID = targetClinic.ClinicID,
                        ReceptionistID = receptionist.ReceptionistID,
                        IsActive = true
                    });
                else { existing.IsActive = true; existing.UpdatedAt = DateTime.UtcNow; }
                changed.Add("clinicId");
            }
        }
        receptionist.UpdatedAt = DateTime.UtcNow;
        receptionist.User.UpdatedAt = DateTime.UtcNow;
        Audit.Record(AuditActions.ReceptionistUpdated, "Receptionist",
            receptionist.ReceptionistID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["targetUserId"] = receptionist.UserID,
                ["targetRole"] = "Receptionist",
                ["clinicId"] = targetClinic?.ClinicID,
                ["changedFields"] = changed.Count == 0 ? "none" : string.Join(":", changed),
            });
        try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex) || DbErrors.IsTransientConflict(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "رقم الهاتف مسجل لحساب آخر", code = "identity_conflict" });
        }
        db.ChangeTracker.Clear();
        var fresh = await db.Receptionists.AsNoTracking().Include(r => r.User)
            .Include(r => r.ClinicReceptionists).ThenInclude(cr => cr.Clinic)
            .FirstAsync(r => r.ReceptionistID == id);
        return Ok(new
        {
            id = fresh.ReceptionistID, userId = fresh.UserID,
            fullName = fresh.User.FullName, email = fresh.User.Email, phone = fresh.User.Phone,
            isActive = fresh.IsActive && fresh.User.IsActive,
            clinics = fresh.ClinicReceptionists.Where(cr => cr.IsActive)
                .Select(cr => new { clinicId = cr.ClinicID, clinicName = cr.Clinic.Name }).ToList()
        });
    }

    [HttpPut("assignments/{doctorId:int}/{clinicId:int}")]
    public async Task<IActionResult> UpdateAssignment(int doctorId, int clinicId, UpdateAssignmentDto dto)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var assignment = await db.DoctorClinics
            .Include(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(dc => dc.Clinic)
            .FirstOrDefaultAsync(dc => dc.DoctorID == doctorId && dc.ClinicID == clinicId);
        if (assignment is null)
        { await tx.RollbackAsync(); return NotFound(new { error = "الارتباط غير موجود" }); }
        var changed = new List<string>();
        if (dto.Price is { } price && assignment.ConsultationPrice != price)
        { assignment.ConsultationPrice = price; changed.Add("price"); }
        if (dto.DurationMinutes is { } duration && assignment.ConsultationDurationMinutes != duration)
        { assignment.ConsultationDurationMinutes = duration; changed.Add("durationMinutes"); }
        // PUT semantics: MaxPatientsPerDay is the full value; null clears the daily cap.
        if (assignment.MaxPatientsPerDay != dto.MaxPatientsPerDay)
        { assignment.MaxPatientsPerDay = dto.MaxPatientsPerDay; changed.Add("maxPatientsPerDay"); }
        assignment.UpdatedAt = DateTime.UtcNow;
        Audit.Record(AuditActions.AssignmentUpdated, "DoctorClinic", $"{doctorId}:{clinicId}",
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctorId,
                ["clinicId"] = clinicId,
                ["changedFields"] = changed.Count == 0 ? "none" : string.Join(":", changed),
            });
        await db.SaveChangesAsync();
        // Duration changes re-derive generated session capacities (booked sessions keep theirs).
        var sync = await SchedulingService.SyncSessionsAsync(db);
        await tx.CommitAsync();
        return Ok(new
        {
            doctorId, doctorName = assignment.Doctor.User.FullName,
            doctorActive = assignment.Doctor.IsActive && assignment.Doctor.User.IsActive,
            clinicId, clinicName = assignment.Clinic.Name, clinicActive = assignment.Clinic.IsActive,
            price = assignment.ConsultationPrice,
            durationMinutes = assignment.ConsultationDurationMinutes,
            maxPatientsPerDay = assignment.MaxPatientsPerDay,
            isActive = assignment.IsActive, sync
        });
    }

    // ---------- No-show strikes ----------
    private static object StrikeDto(NoShowStrike s) => new
    {
        id = s.Id, userId = s.UserID, patientId = s.PatientID, appointmentId = s.AppointmentID,
        kind = s.Kind, points = s.Points,
        createdAtUtc = DateTime.SpecifyKind(s.CreatedAtUtc, DateTimeKind.Utc),
        expiresAtUtc = DateTime.SpecifyKind(s.ExpiresAtUtc, DateTimeKind.Utc),
        revokedAtUtc = s.RevokedAtUtc is { } r ? DateTime.SpecifyKind(r, DateTimeKind.Utc) : (DateTime?)null,
        revokedByUserId = s.RevokedByUserID, revokeReason = s.RevokeReason
    };

    [HttpGet("no-show-strikes")]
    public async Task<IActionResult> NoShowStrikes([FromQuery] int? userId = null)
    {
        var (skip, take) = Pagination.From(HttpContext);
        var q = db.NoShowStrikes.AsNoTracking();
        if (userId is { } uid) q = q.Where(s => s.UserID == uid);
        Pagination.SetTotal(HttpContext, await q.CountAsync());
        var rows = await q.OrderByDescending(s => s.CreatedAtUtc).ThenByDescending(s => s.Id)
            .Skip(skip).Take(take).ToListAsync();
        await AuditListReadAsync("NoShowStrike", rows.Count);
        return Ok(rows.Select(StrikeDto));
    }

    [HttpPost("no-show-strikes/{id:int}/revoke")]
    public async Task<IActionResult> RevokeStrike(int id, RevokeStrikeDto dto)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var strike = await db.NoShowStrikes.FirstOrDefaultAsync(s => s.Id == id);
        if (strike is null)
        { await tx.RollbackAsync(); return NotFound(new { error = "no_show_strike_not_found" }); }
        if (strike.RevokedAtUtc is not null)
        {
            await tx.RollbackAsync();
            return Ok(StrikeDto(strike)); // idempotent replay
        }
        strike.RevokedAtUtc = DateTime.UtcNow;
        strike.RevokedByUserID = Uid;
        strike.RevokeReason = dto.Reason.Trim();
        Audit.Record(AuditActions.NoShowStrikeRevoked, "NoShowStrike", strike.Id.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["strikeId"] = strike.Id,
                ["appointmentId"] = strike.AppointmentID,
                ["patientId"] = strike.PatientID,
                ["targetUserId"] = strike.UserID,
                ["points"] = strike.Points,
            });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(StrikeDto(strike));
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
