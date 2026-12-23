using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using EhGezly.Api.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EhGezly.Api.Services;

/// <summary>
/// Round 6E purpose-specific display authentication constants and credential helpers.
/// Display tokens are opaque random values (never JWTs, never patient/staff credentials)
/// and only their SHA-256 hashes are persisted.
/// </summary>
public static class QueueDisplayAuthentication
{
    public const string Scheme = "QueueDisplay";
    public const string Role = "QueueDisplay";
    public const string DeviceClaim = "egz:display_device";
    public const string SessionClaim = "egz:display_session";
    public const string TokenPrefix = "egdisp_";
    public const string CookieName = "ehgezly-display";
    private const string PairingAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public const int PairingCodeLength = 10; // ~50 bits (B-37)

    public static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>Pairing codes are short-lived; domain-separated hash so a leaked
    /// hash cannot be replayed against other EhGezly hash uses.</summary>
    public static string PairingHash(string code) => Hash("ehgezly-pairing-v1:" + code);

    public static string NewToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var body = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return TokenPrefix + body;
    }

    public static string NewPairingCode()
    {
        var chars = new char[PairingCodeLength];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = PairingAlphabet[RandomNumberGenerator.GetInt32(PairingAlphabet.Length)];
        return new string(chars);
    }

    /// <summary>Normalizes user input without keeping any secret in logs or audit rows.</summary>
    public static string NormalizePairingCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        var sb = new StringBuilder(code.Length);
        foreach (var ch in code)
        {
            if (char.IsWhiteSpace(ch) || ch == '-') continue;
            sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }

    public static ClaimsPrincipal CreatePrincipal(int deviceId, int sessionId)
    {
        var identity = new ClaimsIdentity(Scheme);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, $"display:{deviceId}"));
        identity.AddClaim(new Claim(ClaimTypes.Name, $"display:{deviceId}"));
        identity.AddClaim(new Claim(ClaimTypes.Role, Role));
        identity.AddClaim(new Claim(DeviceClaim, deviceId.ToString()));
        identity.AddClaim(new Claim(SessionClaim, sessionId.ToString()));
        return new ClaimsPrincipal(identity);
    }

    public static bool IsDisplayPrincipal(ClaimsPrincipal? user) =>
        user?.IsInRole(Role) == true && user.HasClaim(c => c.Type == DeviceClaim);

    public static bool TryReadClaims(ClaimsPrincipal? user, out int deviceId, out int sessionId)
    {
        deviceId = 0;
        sessionId = 0;
        if (user is null || !IsDisplayPrincipal(user)) return false;
        return int.TryParse(user.FindFirstValue(DeviceClaim), out deviceId) && deviceId > 0 &&
               int.TryParse(user.FindFirstValue(SessionClaim), out sessionId) && sessionId > 0;
    }

    public static async Task<bool> IsActiveDeviceAsync(AppDbContext db, int deviceId, int sessionId, int? expectedSessionId,
        DateTime nowUtc, CancellationToken ct = default)
    {
        if (expectedSessionId is not null && expectedSessionId.Value != sessionId) return false;
        return await db.QueueDisplayDevices.AsNoTracking().AnyAsync(x =>
            x.Id == deviceId && x.DoctorSessionId == sessionId && x.TokenHash != null &&
            x.PairingConsumedAtUtc != null && x.RevokedAtUtc == null &&
            x.ExpiresAtUtc != null && x.ExpiresAtUtc > nowUtc && x.DoctorSession.IsActive, ct);
    }
}

/// <summary>
/// Authenticates opaque display tokens from Authorization (native clients), a same-origin TV
/// HttpOnly cookie only (no query-token fallback). Non-display tokens return NoResult so the
/// normal JWT bearer scheme remains authoritative for staff/patients.
/// </summary>
public sealed class QueueDisplayAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AppDbContext db,
    TimeProvider clock) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = ExtractToken();
        if (token is null || !token.StartsWith(QueueDisplayAuthentication.TokenPrefix, StringComparison.Ordinal))
            return AuthenticateResult.NoResult();

        var hash = QueueDisplayAuthentication.Hash(token);
        var now = clock.GetUtcNow().UtcDateTime;
        var device = await db.QueueDisplayDevices.AsNoTracking()
            .Where(x => x.TokenHash == hash)
            .Select(x => new
            {
                x.Id, x.DoctorSessionId, x.RevokedAtUtc, x.ExpiresAtUtc,
                x.PairingConsumedAtUtc, SessionActive = x.DoctorSession.IsActive
            })
            .SingleOrDefaultAsync(Context.RequestAborted);

        if (device is null || device.RevokedAtUtc is not null || device.PairingConsumedAtUtc is null ||
            device.ExpiresAtUtc is null || device.ExpiresAtUtc <= now || !device.SessionActive)
            return AuthenticateResult.Fail("display_access_denied");

        // Best-effort last-seen tracking (throttled); failure must never deny a valid display.
        try
        {
            var cutoff = now.AddSeconds(-30);
            await db.QueueDisplayDevices
                .Where(x => x.Id == device.Id && (x.LastSeenAtUtc == null || x.LastSeenAtUtc < cutoff))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAtUtc, now), Context.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No token or database details in logs.
            Logger.LogDebug("Display last-seen update skipped ({ErrorType}).", ex.GetType().Name);
        }

        var principal = QueueDisplayAuthentication.CreatePrincipal(device.Id, device.DoctorSessionId);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    private string? ExtractToken()
    {
        var header = Request.Headers.Authorization.ToString();
        string? token = null;
        if (!string.IsNullOrWhiteSpace(header) && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            token = header[7..].Trim();
        // B-37: no access_token query acceptance (logs/history leak).
        // Same-origin TV sessions use an HttpOnly cookie. Never let it authenticate staff,
        // patient, or financial routes, and never override an explicitly supplied credential.
        if (string.IsNullOrWhiteSpace(header) && string.IsNullOrEmpty(token) &&
            (Request.Path.StartsWithSegments("/api/display") || Request.Path.StartsWithSegments("/hubs/queue")))
            token = Request.Cookies[QueueDisplayAuthentication.CookieName];
        return string.IsNullOrEmpty(token) ? null : token;
    }
}
