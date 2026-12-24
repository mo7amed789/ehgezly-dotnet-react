using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace EhGezly.Api.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController(AppDbContext db, IConfiguration config, IHostEnvironment? env = null,
    ILogger<AuthController>? logger = null, CaptchaService? captcha = null,
    TimeProvider? clock = null) : ControllerBase
{
    private readonly PasswordHasher<User> _hasher = new();
    private AuditService? _audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext, logger);
    // DI supplies the singleton; direct-construction tests get a private store.
    private readonly CaptchaService _captcha = captcha ?? new CaptchaService(clock);
    private DateTime NowUtc => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    /// <summary>Captcha is enforced on register/login unless explicitly
    /// disabled (Captcha:Enabled=false, test hosts) or the Development
    /// DemoMode helpers are active.</summary>
    private bool CaptchaRequired => config.GetValue("Captcha:Enabled", true) && !DemoActive;

    private IActionResult? CheckCaptcha(string? captchaId, string? captchaAnswer) =>
        !CaptchaRequired || _captcha.Verify(captchaId, captchaAnswer)
            ? null
            : BadRequest(new { error = "رمز التحقق غير صحيح أو منتهي، حدّث السؤال وحاول مرة أخرى", code = "captcha_invalid" });

    // Precomputed dummy hash so unknown/inactive accounts cost the same PBKDF2 work
    // as real ones (B-19 timing equalization).
    private static readonly string DummyHash = new PasswordHasher<User>()
        .HashPassword(new User(), "dummy-password-for-timing-equalization-only");

    /// <summary>Demo helpers are active only in Development+DemoMode (B-17). A null env
    /// happens only when unit tests construct the controller directly.</summary>
    private bool DemoActive => config.GetValue("DemoMode", false) && (env?.IsDevelopment() ?? false);

    private bool IsLoopbackRequest()
    {
        if (HttpContext is null) return false;
        // A tunnel/proxy on this machine makes remote visitors look loopback;
        // any forwarding header disqualifies demo helpers entirely.
        if (HttpContext.Request.Headers.ContainsKey("X-Forwarded-For") ||
            HttpContext.Request.Headers.ContainsKey("Forwarded")) return false;
        var ip = HttpContext.Connection.RemoteIpAddress;
        return ip is not null && IPAddress.IsLoopback(ip);
    }

    private async Task<IActionResult> IssueSessionAsync(User user)
    {
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        if (string.IsNullOrEmpty(user.SecurityStamp)) user.SecurityStamp = AuthCookies.NewStamp();
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.UserID.ToString()),
            new(ClaimTypes.Name, user.FullName),
            new(ClaimTypes.Email, user.Email),
            new("sst", user.SecurityStamp),
            new("mcp", user.MustChangePassword ? "1" : "0")
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var token = new JwtSecurityToken(
            issuer: config["Jwt:Issuer"] ?? "EhGezly",
            audience: config["Jwt:Audience"] ?? "EhGezly",
            claims: claims,
            expires: NowUtc.AddMinutes(AuthCookies.LifetimeMinutes(config)),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(AuthCookies.JwtKeyBytes(config)),
                SecurityAlgorithms.HmacSha256));
        var jwt = new JwtSecurityTokenHandler().WriteToken(token);
        if (HttpContext is not null) AuthCookies.Set(HttpContext, config, jwt);
        var userDto = new
        {
            id = user.UserID, fullName = user.FullName, email = user.Email, roles,
            mustChangePassword = user.MustChangePassword
        };
        // Contracts: token in body only for explicit bearer clients.
        return HttpContext is not null && AuthCookies.WantsBearer(HttpContext.Request)
            ? Ok(new { token = jwt, user = userDto })
            : Ok(new { user = userDto });
    }

    /// N-07: atomic failed-attempt counting. The increment is a single
    /// conditional UPDATE (no read-modify-write), so parallel attempts cannot
    /// under-count; reaching 5 sets the 15-minute lockout and resets the
    /// counter in a second conditional update. Attempts already past the
    /// lockout check cannot increment once the lock is set.
    private async Task RecordFailedAttemptAsync(int userId, DateTime now)
    {
        await db.Users.Where(u => u.UserID == userId && u.IsActive &&
                (u.LockoutEndUtc == null || u.LockoutEndUtc <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedLoginCount, u => u.FailedLoginCount + 1));
        await db.Users.Where(u => u.UserID == userId && u.FailedLoginCount >= 5 &&
                (u.LockoutEndUtc == null || u.LockoutEndUtc <= now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.LockoutEndUtc, now.AddMinutes(15))
                .SetProperty(u => u.FailedLoginCount, 0));
        db.ChangeTracker.Clear();
    }

    /// <summary>Arithmetic captcha challenge: {id, question}. The answer is
    /// hashed server-side, expires in 10 minutes, and works exactly once —
    /// fetch a fresh challenge after every failed register/login attempt.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("captcha")]
    [HttpGet("captcha")]
    public IActionResult Captcha()
    {
        var (id, question) = _captcha.Issue();
        return Ok(new { id, question });
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("register")]
    public async Task<IActionResult> Register(RegisterDto dto)
    {
        if (CheckCaptcha(dto.CaptchaId, dto.CaptchaAnswer) is { } captchaError) return captchaError;
        var email = IdentityNormalize.Email(dto.Email);
        var phone = IdentityNormalize.Phone(dto.Phone);
        if (phone is null)
            return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        if (email.EndsWith("@ehgezly.local", StringComparison.Ordinal))
            return BadRequest(new { error = "هذا النطاق محجوز لحسابات تجريبية" });
        if (PasswordPolicy.Validate(dto.Password, email) is { } policyError)
            return BadRequest(new { error = "كلمة المرور ضعيفة أو شائعة؛ اختر 12 حرفًا على الأقل غير متوقعة", code = policyError });
        // Generic-ish conflict (contracts) checked on normalized values.
        if (await db.Users.AnyAsync(u => u.NormalizedEmail == email || u.NormalizedPhone == phone))
            return Conflict(new { error = "البريد الإلكتروني أو رقم الهاتف مسجل بالفعل", code = "identity_conflict" });

        var user = new User
        {
            FullName = dto.FullName.Trim(), Email = email, Phone = phone,
            NormalizedEmail = email, NormalizedPhone = phone,
            SecurityStamp = AuthCookies.NewStamp()
        };
        user.PasswordHash = _hasher.HashPassword(user, dto.Password);
        user.UserRoles.Add(new UserRole { RoleID = Lookup.RolePatient });
        db.Users.Add(user);
        db.Patients.Add(new Patient
        {
            OwnerUser = user, FullName = user.FullName,
            RelationshipType = "Self", Phone = user.Phone
        });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            return Conflict(new { error = "البريد الإلكتروني أو رقم الهاتف مسجل بالفعل", code = "identity_conflict" });
        }
        return await IssueSessionAsync(user);
    }


    /// Doctor account creation is invite-only: the admin generates a secret
    /// one-time link and sends it to the doctor personally. The invite IS
    /// the approval, so a successful registration activates the account
    /// immediately; the doctor then adds their own clinic from their portal.
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("doctor-invite/validate")]
    public async Task<IActionResult> ValidateDoctorInvite(DoctorInviteValidateDto dto)
    {
        var invite = await FindUsableInviteAsync(dto.Token);
        if (invite is null)
            return BadRequest(new { error = "رابط الدعوة غير صالح أو منتهي أو مستخدم من قبل", code = "invite_invalid" });
        return Ok(new
        {
            valid = true,
            invitedName = invite.InvitedName,
            invitedEmail = invite.InvitedEmail,
            expiresAtUtc = invite.ExpiresAtUtc
        });
    }

    private async Task<DoctorInvite?> FindUsableInviteAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) return null;
        var hash = DoctorInvites.Hash(token);
        var invite = await db.DoctorInvites.FirstOrDefaultAsync(i => i.TokenHash == hash);
        if (invite is null || invite.UsedAtUtc is not null ||
            invite.RevokedAtUtc is not null || invite.ExpiresAtUtc <= NowUtc)
            return null;
        return invite;
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("register-doctor")]
    public async Task<IActionResult> RegisterDoctor(DoctorSignupDto dto)
    {
        var invite = await FindUsableInviteAsync(dto.InviteToken);
        if (invite is null)
            return BadRequest(new { error = "إنشاء حساب طبيب يتم برابط دعوة سري من إدارة المنصة فقط", code = "invite_invalid" });
        var email = IdentityNormalize.Email(dto.Email);
        if (invite.InvitedEmail is not null && invite.InvitedEmail != email)
            return BadRequest(new { error = "هذه الدعوة مخصصة لبريد إلكتروني آخر", code = "invite_email_mismatch" });
        var phone = IdentityNormalize.Phone(dto.Phone);
        if (phone is null)
            return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        if (email.EndsWith("@ehgezly.local", StringComparison.Ordinal))
            return BadRequest(new { error = "هذا النطاق محجوز لحسابات تجريبية" });
        if (PasswordPolicy.Validate(dto.Password, email) is { } policyError)
            return BadRequest(new { error = "كلمة المرور ضعيفة أو شائعة؛ اختر 12 حرفًا على الأقل غير متوقعة", code = policyError });
        if (!await db.Specializations.AnyAsync(x => x.SpecializationID == dto.SpecializationID && x.IsActive))
            return BadRequest(new { error = "تخصص غير صالح", code = "invalid_specialization" });
        if (await db.Users.AnyAsync(u => u.NormalizedEmail == email || u.NormalizedPhone == phone))
            return Conflict(new { error = "البريد الإلكتروني أو رقم الهاتف مسجل بالفعل", code = "identity_conflict" });

        var user = new User
        {
            FullName = dto.FullName.Trim(), Email = email, Phone = phone,
            NormalizedEmail = email, NormalizedPhone = phone,
            SecurityStamp = AuthCookies.NewStamp(), IsActive = true
        };
        user.PasswordHash = _hasher.HashPassword(user, dto.Password);
        user.UserRoles.Add(new UserRole { RoleID = Lookup.RoleDoctor });
        var doctor = new Doctor
        {
            User = user, SpecializationID = dto.SpecializationID, IsActive = true,
            ApprovalStatus = DoctorApprovalStatuses.Approved,
            LicenseNumber = dto.LicenseNumber?.Trim(),
            Bio = dto.Bio?.Trim(), ExperienceYears = dto.ExperienceYears,
            ReviewedAtUtc = NowUtc, ReviewedByUserID = invite.CreatedByUserID
        };
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Doctors.Add(doctor);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(); db.ChangeTracker.Clear();
            return Conflict(new { error = "البريد الإلكتروني أو رقم الهاتف مسجل بالفعل", code = "identity_conflict" });
        }
        // Consume the invite atomically: a racing second registration with
        // the same token loses here and rolls back.
        var consumed = await db.DoctorInvites
            .Where(i => i.DoctorInviteID == invite.DoctorInviteID &&
                        i.UsedAtUtc == null && i.RevokedAtUtc == null && i.ExpiresAtUtc > NowUtc)
            .ExecuteUpdateAsync(set => set
                .SetProperty(i => i.UsedAtUtc, NowUtc)
                .SetProperty(i => i.UsedByDoctorID, doctor.DoctorID));
        if (consumed == 0)
        {
            await tx.RollbackAsync(); db.ChangeTracker.Clear();
            return BadRequest(new { error = "رابط الدعوة غير صالح أو مستخدم من قبل", code = "invite_invalid" });
        }
        Audit.RecordAnonymous(AuditActions.DoctorInviteUsed, "DoctorInvite",
            invite.DoctorInviteID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["inviteId"] = invite.DoctorInviteID, ["doctorId"] = doctor.DoctorID,
                ["targetUserId"] = user.UserID, ["specializationId"] = dto.SpecializationID
            });
        var adminIds = await db.UserRoles
            .Where(ur => ur.RoleID == Lookup.RoleAdmin && ur.User.IsActive)
            .Select(ur => ur.UserID).ToListAsync();
        foreach (var adminId in adminIds)
            Mapping.Notify(db, adminId, "طبيب جديد أنشأ حسابه",
                $"أنشأ {user.FullName} حسابه كطبيب من رابط الدعوة، وسيضيف عيادته بنفسه من بوابته.",
                eventKey: $"doctor-invite-used:{invite.DoctorInviteID}");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return await IssueSessionAsync(user);
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginDto dto)
    {
        if (CheckCaptcha(dto.CaptchaId, dto.CaptchaAnswer) is { } captchaError) return captchaError;
        var email = IdentityNormalize.Email(dto.Email);
        if (email.EndsWith("@ehgezly.local", StringComparison.Ordinal) && !DemoActive)
        {
            _hasher.VerifyHashedPassword(new User(), DummyHash, dto.Password);
            return Unauthorized(new { error = "البريد الإلكتروني أو كلمة المرور غير صحيحة", code = "invalid_credentials" });
        }
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == email);
        var now = NowUtc;
        // B-03 lockout: checked before password verification, generic shape + retry hint.
        if (user is { IsActive: true, LockoutEndUtc: { } lockEnd } && lockEnd > now)
        {
            _hasher.VerifyHashedPassword(user, DummyHash, dto.Password);
            var retry = (int)Math.Ceiling((lockEnd - now).TotalSeconds);
            Response.Headers.RetryAfter = retry.ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "account_locked", code = "account_locked", retryAfterSeconds = retry });
        }
        // Pending/rejected doctor applicants: only after proving the password
        // do we reveal the application state (no account enumeration).
        if (user is { IsActive: false } &&
            _hasher.VerifyHashedPassword(user, user.PasswordHash, dto.Password)
                != PasswordVerificationResult.Failed)
        {
            var application = await db.Doctors.AsNoTracking()
                .Where(d => d.UserID == user.UserID)
                .Select(d => new { d.ApprovalStatus, d.RejectionReason })
                .FirstOrDefaultAsync();
            if (application?.ApprovalStatus == DoctorApprovalStatuses.PendingApproval)
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = "طلب انضمامك كطبيب ما زال قيد المراجعة. سنعلمك عند اتخاذ القرار.",
                    code = "doctor_pending_approval"
                });
            if (application?.ApprovalStatus == DoctorApprovalStatuses.Rejected)
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = "تم رفض طلب انضمامك كطبيب." +
                        (string.IsNullOrWhiteSpace(application.RejectionReason)
                            ? "" : $" السبب: {application.RejectionReason}"),
                    code = "doctor_application_rejected"
                });
        }
        var passwordOk = user is not null && user.IsActive &&
            _hasher.VerifyHashedPassword(user, user.PasswordHash, dto.Password)
                != PasswordVerificationResult.Failed;
        if (!passwordOk)
        {
            if (user is null)
                _hasher.VerifyHashedPassword(new User(), DummyHash, dto.Password);
            else
                await RecordFailedAttemptAsync(user.UserID, now); // count inactive too
            var failure = Audit.RecordAnonymous(AuditActions.Login, "User", null, AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["method"] = "password", ["errorCode"] = "invalid_credentials" });
            await Audit.TrySaveStandaloneAsync(failure);
            return Unauthorized(new { error = "البريد الإلكتروني أو كلمة المرور غير صحيحة", code = "invalid_credentials" });
        }
        if (_hasher.VerifyHashedPassword(user!, user!.PasswordHash, dto.Password) == PasswordVerificationResult.SuccessRehashNeeded)
            user.PasswordHash = _hasher.HashPassword(user, dto.Password);
        user!.FailedLoginCount = 0;
        user.LockoutEndUtc = null;
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        user.LastLoginAt = now;
        Audit.RecordUserAccount(user.UserID, roles, AuditActions.Login, "User", user.UserID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["method"] = "password" });
        await db.SaveChangesAsync();
        return await IssueSessionAsync(user);
    }

    /// DEV-ONLY one-click demo portals: Development+DemoMode+loopback+rate limit (B-17).
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("demo")]
    public async Task<IActionResult> Demo(DemoLoginDto dto)
    {
        if (!DemoActive || !IsLoopbackRequest())
            return NotFound(new { error = "وضع التجربة غير مفعّل" });
        var email = dto.Role switch
        {
            "Patient" => "patient@ehgezly.local",
            "Doctor" => "doctor@ehgezly.local",
            "Receptionist" => "reception@ehgezly.local",
            "PlatformAdmin" => "admin@ehgezly.local",
            _ => null
        };
        if (email is null) return BadRequest(new { error = "دور غير معروف" });
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == email && u.IsActive);
        if (user is null) return NotFound(new { error = "الحساب التجريبي غير موجود" });
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        user.LastLoginAt = NowUtc;
        Audit.RecordUserAccount(user.UserID, roles, AuditActions.Login, "User", user.UserID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["method"] = "demo" });
        await db.SaveChangesAsync();
        return await IssueSessionAsync(user);
    }

    [AllowAnonymous]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        // Revoke server-side: rotating the stamp kills this token (and every
        // other session of the account) instead of only clearing the cookie.
        var id = CurrentUser.Id(User);
        if (id > 0)
            await db.Users.Where(u => u.UserID == id)
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.SecurityStamp, AuthCookies.NewStamp()));
        if (HttpContext is not null) AuthCookies.Clear(HttpContext, config);
        return Ok(new { ok = true });
    }

    [Authorize]
    [EnableRateLimiting("auth")] // N-07: same credential-endpoint budget as login
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword(ChangePasswordDto dto)
    {
        var id = CurrentUser.Id(User);
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserID == id && u.IsActive);
        if (user is null) return Unauthorized();
        var now = NowUtc;
        // N-07: a locked account cannot keep guessing the current password here.
        if (user.LockoutEndUtc is { } lockEnd && lockEnd > now)
        {
            var retry = (int)Math.Ceiling((lockEnd - now).TotalSeconds);
            Response.Headers.RetryAfter = retry.ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "account_locked", code = "account_locked", retryAfterSeconds = retry });
        }
        if (_hasher.VerifyHashedPassword(user, user.PasswordHash, dto.CurrentPassword)
            == PasswordVerificationResult.Failed)
        {
            await RecordFailedAttemptAsync(user.UserID, now); // N-07 failure counting
            return BadRequest(new { error = "كلمة المرور الحالية غير صحيحة", code = "invalid_current_password" });
        }
        if (string.Equals(dto.NewPassword, dto.CurrentPassword, StringComparison.Ordinal))
            return BadRequest(new { error = "كلمة المرور الجديدة يجب أن تختلف عن الحالية", code = "password_unchanged" });
        if (PasswordPolicy.Validate(dto.NewPassword, user.Email) is { } policyError)
            return BadRequest(new { error = "كلمة المرور ضعيفة أو شائعة؛ اختر 12 حرفًا على الأقل غير متوقعة", code = policyError });
        user.PasswordHash = _hasher.HashPassword(user, dto.NewPassword);
        user.MustChangePassword = false;
        user.FailedLoginCount = 0; // N-07: proven current password clears failures
        user.LockoutEndUtc = null;
        user.SecurityStamp = AuthCookies.NewStamp(); // revoke other sessions (B-02)
        user.UpdatedAt = NowUtc;
        await PasswordResetLinks.RevokeAllAsync(db, user.UserID, NowUtc);
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        Audit.RecordUserAccount(user.UserID, roles, AuditActions.PasswordReset, "User",
            user.UserID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?> { ["method"] = "change_password" });
        await db.SaveChangesAsync();
        return await IssueSessionAsync(user);
    }

    /// <summary>
    /// Public "forgot password" request. There is no email sending: this
    /// always answers the same generic 200 (no account enumeration), and when
    /// the account exists the PlatformAdmins get an in-app notification so
    /// they can generate a manual reset link and hand it over personally.
    /// A 30-minute per-account cooldown prevents notification flooding.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("password-reset/request")]
    public async Task<IActionResult> PasswordResetRequest(PasswordResetRequestDto dto)
    {
        var email = IdentityNormalize.Email(dto.Email);
        var now = NowUtc;
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == email && u.IsActive);
        var inCooldown = user?.PasswordResetRequestedAtUtc is { } prev && prev.AddMinutes(30) > now;
        if (user is not null && !inCooldown)
        {
            user.PasswordResetRequestedAtUtc = now;
            var adminIds = await db.UserRoles
                .Where(ur => ur.RoleID == Lookup.RoleAdmin && ur.User.IsActive)
                .Select(ur => ur.UserID).ToListAsync();
            foreach (var adminId in adminIds)
                Mapping.Notify(db, adminId, "طلب إعادة تعيين كلمة مرور",
                    $"طلب {user.FullName} ({user.Email}) إعادة تعيين كلمة المرور. أنشئ رابطًا سريًا من صفحة المستخدمين وسلّمه له شخصيًا.",
                    eventKey: $"password-reset-request:{user.UserID}:{now.Ticks}");
            await db.SaveChangesAsync();
        }
        var req = Audit.RecordAnonymous(AuditActions.PasswordResetRequested, "User", user?.UserID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["accountFound"] = user is not null });
        await Audit.TrySaveStandaloneAsync(req);
        return Ok(new
        {
            ok = true,
            message = "إذا كان الحساب مسجلاً لدينا فسيتواصل معك فريق العيادة لتسليمك رابط إعادة تعيين كلمة المرور."
        });
    }

    /// <summary>
    /// Consumes a manual reset link exactly once (atomic conditional update).
    /// A weak or unchanged password is rejected WITHOUT burning the link, so
    /// the user can retry from the same link until it expires (2 hours).
    /// Success rotates the security stamp, revoking every existing session.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword(ResetPasswordDto dto)
    {
        var now = NowUtc;
        var hash = PasswordResetLinks.Hash(dto.Token ?? "");
        var link = await db.PasswordResetLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.TokenHash == hash);
        var user = link is null ? null
            : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserID == link.UserID);
        if (link is null || user is null || !user.IsActive ||
            link.UsedAtUtc is not null || link.RevokedAtUtc is not null || link.ExpiresAtUtc <= now)
        {
            var failure = Audit.RecordAnonymous(AuditActions.PasswordReset, "User", null, AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["method"] = "reset_token", ["errorCode"] = "invalid_or_expired_token" });
            await Audit.TrySaveStandaloneAsync(failure);
            return BadRequest(new
            {
                error = "رابط إعادة التعيين غير صالح أو منتهي أو مستخدم من قبل؛ اطلب رابطًا جديدًا من العيادة",
                code = "invalid_or_expired_token"
            });
        }
        if (_hasher.VerifyHashedPassword(user, user.PasswordHash, dto.NewPassword) != PasswordVerificationResult.Failed)
            return BadRequest(new { error = "كلمة المرور الجديدة يجب أن تختلف عن الحالية", code = "password_unchanged" });
        if (PasswordPolicy.Validate(dto.NewPassword, user.Email) is { } policyError)
            return BadRequest(new { error = "كلمة المرور ضعيفة أو شائعة؛ اختر 12 حرفًا على الأقل غير متوقعة", code = policyError });

        await using var tx = await db.Database.BeginTransactionAsync();
        // Atomic single-use: a racing second consume updates 0 rows.
        var consumed = await db.PasswordResetLinks
            .Where(l => l.PasswordResetLinkID == link.PasswordResetLinkID &&
                        l.UsedAtUtc == null && l.RevokedAtUtc == null && l.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(set => set.SetProperty(l => l.UsedAtUtc, now));
        if (consumed != 1)
        {
            await tx.RollbackAsync();
            return BadRequest(new
            {
                error = "رابط إعادة التعيين غير صالح أو مستخدم من قبل؛ اطلب رابطًا جديدًا من العيادة",
                code = "invalid_or_expired_token"
            });
        }
        var tracked = await db.Users.FirstAsync(u => u.UserID == user.UserID);
        tracked.PasswordHash = _hasher.HashPassword(tracked, dto.NewPassword);
        tracked.MustChangePassword = false;
        tracked.FailedLoginCount = 0;
        tracked.LockoutEndUtc = null;
        tracked.SecurityStamp = AuthCookies.NewStamp(); // revoke all sessions
        tracked.PasswordResetRequestedAtUtc = null;
        tracked.UpdatedAt = now;
        await PasswordResetLinks.RevokeAllAsync(db, user.UserID, now);
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        Audit.RecordUserAccount(user.UserID, roles, AuditActions.PasswordReset, "User", user.UserID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["method"] = "reset_token" });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { ok = true });
    }

    /// <summary>
    /// Update own profile (name + phone only). Email and roles cannot change here; the phone
    /// is normalized and must stay unique across accounts. The Self patient profile mirrors
    /// the account name/phone so bookings never show stale identity data.
    /// </summary>
    [Authorize]
    [HttpPut("/api/me")]
    public async Task<IActionResult> UpdateMe(UpdateMeDto dto)
    {
        var id = CurrentUser.Id(User);
        if (id <= 0) return Unauthorized();
        var phone = IdentityNormalize.Phone(dto.Phone);
        if (phone is null)
            return BadRequest(new { error = "رقم الهاتف غير صالح", code = "invalid_phone" });
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ChangeTracker.Clear();
        var user = await db.Users.Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.UserID == id && u.IsActive);
        if (user is null) { await tx.RollbackAsync(); return Unauthorized(); }
        if (await db.Users.AnyAsync(u => u.UserID != id && u.NormalizedPhone == phone))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "رقم الهاتف مسجل لحساب آخر", code = "identity_conflict" });
        }
        var changed = new List<string>();
        var fullName = dto.FullName.Trim();
        if (user.FullName != fullName) changed.Add("fullName");
        if (user.NormalizedPhone != phone) changed.Add("phone");
        user.FullName = fullName;
        user.Phone = phone;
        user.NormalizedPhone = phone;
        user.UpdatedAt = NowUtc;
        var self = await db.Patients.FirstOrDefaultAsync(p =>
            p.OwnerUserID == id && p.RelationshipType == "Self" && p.IsActive);
        if (self is not null)
        {
            self.FullName = fullName;
            self.Phone = phone;
            self.UpdatedAt = NowUtc;
        }
        Audit.Record(AuditActions.UserProfileUpdated, "User", user.UserID.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["targetUserId"] = user.UserID,
                ["changedFields"] = changed.Count == 0 ? "none" : string.Join(":", changed),
            });
        try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex) || DbErrors.IsTransientConflict(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "رقم الهاتف مسجل لحساب آخر", code = "identity_conflict" });
        }
        return Ok(new
        {
            id = user.UserID, fullName = user.FullName, email = user.Email,
            phone = user.Phone,
            roles = user.UserRoles.Select(ur => ur.Role.RoleName).ToArray(),
            mustChangePassword = user.MustChangePassword
        });
    }

    [Authorize]
    [HttpGet("/api/me")]
    public async Task<IActionResult> Me()
    {
        var id = CurrentUser.Id(User);
        if (id <= 0) return Unauthorized();
        var user = await db.Users.AsNoTracking().Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.UserID == id && u.IsActive);
        if (user is null) return Unauthorized();
        object? doctorSetup = null;
        if (user.UserRoles.Any(ur => ur.Role.RoleName == "Doctor"))
        {
            var doctor = await db.Doctors.AsNoTracking()
                .FirstOrDefaultAsync(d => d.UserID == id);
            if (doctor is not null)
            {
                var hasAssignment = await db.DoctorClinics.AnyAsync(dc =>
                    dc.DoctorID == doctor.DoctorID && dc.IsActive && dc.Clinic.IsActive);
                var hasSchedule = await db.DoctorSchedules.AnyAsync(sc =>
                    sc.DoctorID == doctor.DoctorID && sc.IsActive &&
                    sc.DoctorClinic.IsActive && sc.DoctorClinic.Clinic.IsActive);
                doctorSetup = new
                {
                    approvalStatus = doctor.ApprovalStatus,
                    hasActiveAssignment = hasAssignment,
                    hasActiveSchedule = hasSchedule,
                    // Public search lists active assignments; booking needs a schedule.
                    isVisibleToPatients = doctor.IsActive && hasAssignment,
                    isBookable = doctor.IsActive && hasAssignment && hasSchedule
                };
            }
        }
        return Ok(new
        {
            id = user.UserID, fullName = user.FullName, email = user.Email,
            phone = user.Phone,
            roles = user.UserRoles.Select(ur => ur.Role.RoleName).ToArray(),
            mustChangePassword = user.MustChangePassword,
            doctorSetup
        });
    }
}
