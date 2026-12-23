using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>
    /// Demo helpers (one-click demo logins and the reset token shown in the response because
    /// no mail sender is wired) are only active when DemoMode=true AND the host environment
    /// is Development. A null env only happens when unit tests construct the controller
    /// directly and is treated as Development.
    /// </summary>
    private bool DemoActive => config.GetValue("DemoMode", false) && (env?.IsDevelopment() ?? true);

    private async Task<object> IssueTokenAsync(User user)
    {
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(
            config["Jwt:Key"] ?? throw new InvalidOperationException("Jwt:Key is not configured")));
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.UserID.ToString()),
            new(ClaimTypes.Name, user.FullName),
            new(ClaimTypes.Email, user.Email)
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var token = new JwtSecurityToken(
            issuer: config["Jwt:Issuer"] ?? "EhGezly",
            audience: config["Jwt:Audience"] ?? "EhGezly",
            claims: claims,
            expires: DateTime.UtcNow.AddDays(7),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new
        {
            token = new JwtSecurityTokenHandler().WriteToken(token),
            user = new { id = user.UserID, fullName = user.FullName, email = user.Email, roles }
        };
    }

    [EnableRateLimiting("auth")]
    [HttpPost("register")]
    public async Task<IActionResult> Register(RegisterDto dto)
    {
        var email = dto.Email.Trim().ToLowerInvariant();
        if (email.EndsWith("@ehgezly.local"))
            return BadRequest(new { error = "هذا النطاق محجوز لحسابات تجريبية" });
        if (await db.Users.AnyAsync(u => u.Email == email))
            return Conflict(new { error = "البريد الإلكتروني مسجل بالفعل" });
        if (await db.Users.AnyAsync(u => u.Phone == dto.Phone.Trim()))
            return Conflict(new { error = "رقم الهاتف مسجل بالفعل" });

        var user = new User
        {
            FullName = dto.FullName.Trim(), Email = email, Phone = dto.Phone.Trim()
        };
        user.PasswordHash = _hasher.HashPassword(user, dto.Password);
        user.UserRoles.Add(new UserRole { RoleID = Lookup.RolePatient });
        db.Users.Add(user);
        db.Patients.Add(new Patient
        {
            OwnerUser = user, FullName = user.FullName,
            RelationshipType = "Self", Phone = user.Phone
        });
        await db.SaveChangesAsync();
        return Ok(await IssueTokenAsync(user));
    }

    [EnableRateLimiting("auth")]
    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginDto dto)
    {
        var email = dto.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email && u.IsActive);
        if (user is null ||
            _hasher.VerifyHashedPassword(user, user.PasswordHash, dto.Password)
                == PasswordVerificationResult.Failed)
        {
            // Auth failures are audited in a separate transaction (no mutation happened); safe
            // metadata only — never the email, password, hash or token.
            var failure = Audit.RecordAnonymous(AuditActions.Login, "User", null, AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["method"] = "password", ["errorCode"] = "invalid_credentials" });
            await Audit.TrySaveStandaloneAsync(failure);
            return Unauthorized(new { error = "البريد الإلكتروني أو كلمة المرور غير صحيحة" });
        }
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        user.LastLoginAt = DateTime.UtcNow;
        // Login success + audit commit atomically in one SaveChanges.
        Audit.RecordUserAccount(user.UserID, roles, AuditActions.Login, "User", user.UserID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["method"] = "password" });
        await db.SaveChangesAsync();
        return Ok(await IssueTokenAsync(user));
    }

    /// DEV-ONLY one-click demo portals. Disabled when DemoMode=false in config.
    [HttpPost("demo")]
    public async Task<IActionResult> Demo(DemoLoginDto dto)
    {
        if (!DemoActive)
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
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email);
        if (user is null) return NotFound(new { error = "الحساب التجريبي غير موجود" });
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        user.LastLoginAt = DateTime.UtcNow;
        Audit.RecordUserAccount(user.UserID, roles, AuditActions.Login, "User", user.UserID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["method"] = "demo" });
        await db.SaveChangesAsync();
        return Ok(await IssueTokenAsync(user));
    }

    /// <summary>
    /// Requests a password reset. Always answers OK (no account enumeration).
    /// The reset token is echoed back ONLY in Development with DemoMode=true, because no
    /// email/SMS sender is wired there; in every other environment the response is the
    /// same generic OK without a token (wire a real sender before production use).
    /// </summary>
    [EnableRateLimiting("auth")]
    [HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordDto dto)
    {
        var email = dto.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email && u.IsActive);
        object? demo = null;
        if (user is not null)
        {
            var issuedAt = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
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
            if (DemoActive)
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
        // Reset request is recorded for both known and unknown emails (accountFound only, never
        // the token/email). The HTTP response stays identical to avoid account enumeration.
        // Knowing an email does not establish actor identity: the account is only the target.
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

    [EnableRateLimiting("auth")]
    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword(ResetPasswordDto dto)
    {
        var validated = await Resets.ValidateAsync(db, dto.Token.Trim());
        if (validated.User is null)
        {
            // Rate-limited endpoint; only a safe classification is stored (never the token).
            var failure = Audit.RecordAnonymous(AuditActions.PasswordReset, "User", null, AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["method"] = "reset_token", ["errorCode"] = "invalid_or_expired_token" });
            await Audit.TrySaveStandaloneAsync(failure);
            return BadRequest(new { error = validated.Error });
        }
        var user = validated.User;
        user.PasswordHash = _hasher.HashPassword(user, dto.NewPassword);
        user.PasswordResetIssuedAtUtc = null;
        user.UpdatedAt = DateTime.UtcNow;
        var roles = await db.UserRoles.Where(ur => ur.UserID == user.UserID)
            .Select(ur => ur.Role.RoleName).ToListAsync();
        // Password change + success audit commit atomically in one SaveChanges.
        Audit.RecordUserAccount(user.UserID, roles, AuditActions.PasswordReset, "User", user.UserID.ToString(),
            AuditOutcomes.Success, new Dictionary<string, object?> { ["method"] = "reset_token" });
        await db.SaveChangesAsync();
        return Ok(new { ok = true });
    }

    [Authorize]
    [HttpGet("/api/me")]
    public async Task<IActionResult> Me()
    {
        var id = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await db.Users.Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.UserID == id);
        if (user is null) return Unauthorized();
        return Ok(new
        {
            id = user.UserID, fullName = user.FullName, email = user.Email,
            phone = user.Phone,
            roles = user.UserRoles.Select(ur => ur.Role.RoleName).ToArray()
        });
    }
}
