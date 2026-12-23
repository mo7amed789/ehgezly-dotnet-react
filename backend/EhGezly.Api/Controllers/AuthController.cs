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
    ILogger<AuthController>? logger = null, PasswordResetService? resetService = null,
    TimeProvider? clock = null) : ControllerBase
{
    private readonly PasswordHasher<User> _hasher = new();
    private AuditService? _audit;
    private AuditService Audit => _audit ??= AuditService.ForHttp(db, HttpContext, logger);
    private PasswordResetService Resets => resetService ?? new PasswordResetService(config);
    private DateTime NowUtc => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    // Precomputed dummy hash so unknown/inactive accounts cost the same PBKDF2 work
    // as real ones (B-19 timing equalization).
    private static readonly string DummyHash = new PasswordHasher<User>()
        .HashPassword(new User(), "dummy-password-for-timing-equalization-only");

    /// <summary>Demo helpers are active only in Development+DemoMode (B-17). A null env
    /// happens only when unit tests construct the controller directly.</summary>
    private bool DemoActive => config.GetValue("DemoMode", false) && (env?.IsDevelopment() ?? true);

    private bool IsLoopbackRequest()
    {
        var ip = HttpContext?.Connection.RemoteIpAddress;
        return ip is null || IPAddress.IsLoopback(ip); // null = direct-controller tests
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

    private void EnqueueEmailVerification(User user, DateTime issuedAt)
    {
        user.EmailVerificationIssuedAtUtc = issuedAt;
        NotificationOutboxService.EnqueueEmail(db, user.UserID, "EmailVerificationRequested",
            "email_verification",
            new { userId = user.UserID, issuedAtUtc = issuedAt },
            deduplicationKey: $"email-verify:{user.UserID}:{issuedAt.Ticks}",
            availableAtUtc: issuedAt);
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("register")]
    public async Task<IActionResult> Register(RegisterDto dto)
    {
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
        EnqueueEmailVerification(user, NowUtc);
        await db.SaveChangesAsync();
        return await IssueSessionAsync(user);
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginDto dto)
    {
        var email = IdentityNormalize.Email(dto.Email);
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
        var passwordOk = user is not null && user.IsActive &&
            _hasher.VerifyHashedPassword(user, user.PasswordHash, dto.Password)
                != PasswordVerificationResult.Failed;
        if (!passwordOk)
        {
            if (user is null || !user.IsActive)
                _hasher.VerifyHashedPassword(new User(), DummyHash, dto.Password);
            else
                await RecordFailedAttemptAsync(user.UserID, now); // N-07 atomic
            var failure = Audit.RecordAnonymous(AuditActions.Login, "User", null, AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["method"] = "password", ["errorCode"] = "invalid_credentials" });
            await Audit.TrySaveStandaloneAsync(failure);
            return Unauthorized(new { error = "البريد الإلكتروني أو كلمة المرور غير صحيحة", code = "invalid_credentials" });
        }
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
    public IActionResult Logout()
    {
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
        if (PasswordPolicy.Validate(dto.NewPassword, user.Email) is { } policyError)
            return BadRequest(new { error = "كلمة المرور ضعيفة أو شائعة؛ اختر 12 حرفًا على الأقل غير متوقعة", code = policyError });
        user.PasswordHash = _hasher.HashPassword(user, dto.NewPassword);
        user.MustChangePassword = false;
        user.FailedLoginCount = 0; // N-07: proven current password clears failures
        user.LockoutEndUtc = null;
        user.SecurityStamp = AuthCookies.NewStamp(); // revoke other sessions (B-02)
        user.PasswordResetIssuedAtUtc = null;
        user.UpdatedAt = NowUtc;
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        Audit.RecordUserAccount(user.UserID, roles, AuditActions.PasswordReset, "User",
            user.UserID.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?> { ["method"] = "change_password" });
        await db.SaveChangesAsync();
        return await IssueSessionAsync(user);
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("verify-email")]
    public async Task<IActionResult> VerifyEmail(VerifyEmailDto dto)
    {
        var user = await Resets.ValidateEmailVerificationAsync(db, dto.Token.Trim());
        if (user is null)
            return BadRequest(new { error = "رمز التحقق غير صالح أو منتهي", code = "invalid_verification_token" });
        user.EmailConfirmed = true;
        user.EmailVerificationIssuedAtUtc = null;
        user.UpdatedAt = NowUtc;
        await db.SaveChangesAsync();
        return Ok(new { ok = true });
    }

    [Authorize]
    [HttpPost("resend-verification")]
    public async Task<IActionResult> ResendVerification()
    {
        var id = CurrentUser.Id(User);
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserID == id && u.IsActive);
        if (user is null) return Unauthorized();
        if (!user.EmailConfirmed)
        {
            var now = NowUtc;
            // 5-minute cooldown, same as password reset (B-18 pattern).
            if (user.EmailVerificationIssuedAtUtc is null ||
                user.EmailVerificationIssuedAtUtc.Value.AddMinutes(5) <= now)
            {
                EnqueueEmailVerification(user, now);
                await db.SaveChangesAsync();
            }
        }
        return Ok(new { ok = true });
    }

    /// <summary>Always answers OK (no enumeration). 5-minute per-account cooldown (B-18):
    /// inside the cooldown nothing is reissued/resent and no demo token is echoed.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordDto dto)
    {
        var email = IdentityNormalize.Email(dto.Email);
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == email && u.IsActive);
        object? demo = null;
        var now = NowUtc;
        var inCooldown = user?.PasswordResetIssuedAtUtc is { } prev && prev.AddMinutes(5) > now;
        if (user is not null && !inCooldown)
        {
            var issuedAt = now;
            if (user.PasswordResetIssuedAtUtc is { } previous && issuedAt <= previous)
                issuedAt = previous.AddTicks(1);
            user.PasswordResetIssuedAtUtc = issuedAt;
            var language = await db.NotificationPreferences.Where(p => p.UserID == user.UserID)
                .Select(p => p.PreferredLanguage).FirstOrDefaultAsync() ?? "ar";
            NotificationOutboxService.EnqueueEmail(db, user.UserID, "PasswordResetRequested", "password_reset",
                new { userId = user.UserID, issuedAtUtc = issuedAt, expiresAtUtc = Resets.ExpiresAtUtc(issuedAt) },
                language: language, deduplicationKey: $"password-reset:{user.UserID}:{issuedAt.Ticks}",
                availableAtUtc: issuedAt);
            await db.SaveChangesAsync();
            if (DemoActive && IsLoopbackRequest())
            {
                var token = Resets.CreateToken(user, issuedAt);
                demo = new
                {
                    token,
                    expiresInMinutes = PasswordResetService.TokenLifetimeMinutes,
                    note = "وضع التجربة: الرمز يظهر هنا لأن إرسال البريد غير مفعّل"
                };
            }
        }
        var req = Audit.RecordAnonymous(AuditActions.PasswordResetRequested, "User", user?.UserID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["accountFound"] = user is not null });
        await Audit.TrySaveStandaloneAsync(req);
        return Ok(new
        {
            ok = true,
            message = "إذا كان البريد مسجلاً لدينا فستصلك رسالة تحتوي على رابط إعادة تعيين كلمة المرور.",
            demo
        });
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword(ResetPasswordDto dto)
    {
        var validated = await Resets.ValidateAsync(db, dto.Token.Trim());
        if (validated.User is null)
        {
            var failure = Audit.RecordAnonymous(AuditActions.PasswordReset, "User", null, AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["method"] = "reset_token", ["errorCode"] = "invalid_or_expired_token" });
            await Audit.TrySaveStandaloneAsync(failure);
            return BadRequest(new { error = validated.Error });
        }
        var user = validated.User;
        if (PasswordPolicy.Validate(dto.NewPassword, user.Email) is { } policyError)
            return BadRequest(new { error = "كلمة المرور ضعيفة أو شائعة؛ اختر 12 حرفًا على الأقل غير متوقعة", code = policyError });
        // B-18: atomic single-use — conditional update on the issued-at value that was
        // validated; a concurrent reset with the same token updates 0 rows.
        var issuedAt = user.PasswordResetIssuedAtUtc!.Value;
        var newHash = _hasher.HashPassword(user, dto.NewPassword);
        var rows = await db.Users
            .Where(u => u.UserID == user.UserID && u.PasswordResetIssuedAtUtc == issuedAt && u.IsActive)
            .ExecuteUpdateAsync(set => set
                .SetProperty(u => u.PasswordHash, newHash)
                .SetProperty(u => u.PasswordResetIssuedAtUtc, (DateTime?)null)
                .SetProperty(u => u.SecurityStamp, AuthCookies.NewStamp())
                .SetProperty(u => u.FailedLoginCount, 0)
                .SetProperty(u => u.LockoutEndUtc, (DateTime?)null)
                // N-11: the reset link proved mailbox control and set a fresh
                // password, so neither a forced change nor email confirmation
                // may remain outstanding (admin-created users included).
                .SetProperty(u => u.MustChangePassword, false)
                .SetProperty(u => u.EmailConfirmed, true)
                .SetProperty(u => u.UpdatedAt, NowUtc));
        if (rows != 1)
            return BadRequest(new { error = "رمز إعادة التعيين غير صالح أو تم استخدامه بالفعل" });
        db.ChangeTracker.Clear();
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        Audit.RecordUserAccount(user.UserID, roles, AuditActions.PasswordReset, "User", user.UserID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["method"] = "reset_token" });
        await db.SaveChangesAsync();
        return Ok(new { ok = true });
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
        return Ok(new
        {
            id = user.UserID, fullName = user.FullName, email = user.Email,
            phone = user.Phone,
            roles = user.UserRoles.Select(ur => ur.Role.RoleName).ToArray(),
            mustChangePassword = user.MustChangePassword,
            emailConfirmed = user.EmailConfirmed
        });
    }
}
