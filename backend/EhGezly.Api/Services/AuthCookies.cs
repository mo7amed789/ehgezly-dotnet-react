using System.Security.Cryptography;
using System.Text;

namespace EhGezly.Api.Services;

/// <summary>Auth transport contracts: HttpOnly cookie + optional bearer body token,
/// CSRF header for cookie mutations, JWT lifetime/key handling (B-02/B-20).</summary>
public static class AuthCookies
{
    public const string CookieName = "ehgezly-auth";
    public const string CsrfHeader = "X-EhGezly-Client";
    public const string AuthModeHeader = "X-Auth-Mode";

    public static int LifetimeMinutes(IConfiguration config) =>
        Math.Clamp(config.GetValue("Jwt:LifetimeMinutes", 120), 15, 720);

    public static bool WantsBearer(HttpRequest request) =>
        string.Equals(request.Headers[AuthModeHeader].ToString(), "bearer", StringComparison.OrdinalIgnoreCase);

    public static void Set(HttpContext http, IConfiguration config, string token)
    {
        var secure = http.Request.IsHttps ||
            string.Equals(http.RequestServices?.GetService<IHostEnvironment>()?.EnvironmentName,
                "Production", StringComparison.OrdinalIgnoreCase);
        http.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Path = "/",
            SameSite = SameSiteMode.Lax,
            Secure = secure,
            MaxAge = TimeSpan.FromMinutes(LifetimeMinutes(config)),
            IsEssential = true
        });
    }

    public static void Clear(HttpContext http, IConfiguration? config = null)
    {
        var secure = http.Request.IsHttps ||
            string.Equals(http.RequestServices?.GetService<IHostEnvironment>()?.EnvironmentName,
                "Production", StringComparison.OrdinalIgnoreCase);
        http.Response.Cookies.Append(CookieName, "", new CookieOptions
        {
            HttpOnly = true, Path = "/", SameSite = SameSiteMode.Lax, Secure = secure,
            Expires = DateTimeOffset.UnixEpoch, MaxAge = TimeSpan.Zero, IsEssential = true
        });
    }

    /// <summary>Signing key bytes: base64-decoded when the configured value is base64-looking
    /// and decodes to >=32 bytes, else UTF-8. Program validates strength at startup.</summary>
    public static byte[] JwtKeyBytes(IConfiguration config)
    {
        var key = config["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("Jwt:Key is not configured");
        return KeyBytes(key.Trim());
    }

    public static byte[] KeyBytes(string key)
    {
        if (TryDecodeBase64(key, out var decoded) && decoded.Length >= 32) return decoded;
        return Encoding.UTF8.GetBytes(key);
    }

    public static bool TryDecodeBase64(string value, out byte[] decoded)
    {
        decoded = [];
        if (value.Length < 40 || value.Length % 4 != 0) return false;
        foreach (var c in value)
            if (!char.IsLetterOrDigit(c) && c is not ('+' or '/' or '=')) return false;
        try { decoded = Convert.FromBase64String(value); return true; }
        catch (FormatException) { return false; }
    }

    /// <summary>B-20: >=64 bytes after base64 decode, or >=64 chars with real entropy
    /// (distinct chars + character classes). Placeholders always rejected.</summary>
    public static bool IsStrongKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        key = key.Trim();
        var upper = key.ToUpperInvariant();
        if (upper.Contains("REPLACE") || upper.Contains("CHANGE") || upper.Contains("PLACEHOLDER") ||
            upper.Contains("DEV-ONLY") || upper.Contains("EXAMPLE") || upper.Contains("YOUR_") ||
            upper.Contains("YOUR-") || upper.Contains("SECRET-KEY") || upper.Contains("PASSWORD"))
            return false;
        if (TryDecodeBase64(key, out var decoded))
            return decoded.Length >= 64 && decoded.Distinct().Count() >= 24;
        if (key.Length < 64) return false;
        var classes = (key.Any(char.IsLower) ? 1 : 0) + (key.Any(char.IsUpper) ? 1 : 0) +
                      (key.Any(char.IsDigit) ? 1 : 0) + (key.Any(c => !char.IsLetterOrDigit(c)) ? 1 : 0);
        return key.Distinct().Count() >= 20 && classes >= 3;
    }

    public static string NewStamp() => Guid.NewGuid().ToString("N");
    public static string EphemeralKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
}

/// <summary>Pagination contract: ?skip=&amp;take= (default 100, max 500), array shape kept,
/// X-Total-Count header carries the unpaged total.</summary>
public static class Pagination
{
    public static (int Skip, int Take) From(HttpContext http, int defaultTake = 100)
    {
        var q = http.Request.Query;
        var skip = int.TryParse(q["skip"], out var s) ? Math.Clamp(s, 0, 100000) : 0;
        var take = int.TryParse(q["take"], out var t) ? t : defaultTake;
        take = Math.Clamp(take, 1, 500);
        return (skip, take);
    }

    public static void SetTotal(HttpContext http, long total) =>
        http.Response.Headers["X-Total-Count"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>SQLite/EF error classification (Low-1): only busy/locked/concurrency are
/// retryable conflicts; unique violations map to 409; everything else stays a 500.</summary>
public static class DbErrors
{
    private static (int Code, int Extended) SqliteCodes(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e.GetType().Name != "SqliteException") continue;
            var code = e.GetType().GetProperty("SqliteErrorCode")?.GetValue(e) as int? ?? 0;
            var ext = e.GetType().GetProperty("SqliteExtendedErrorCode")?.GetValue(e) as int? ?? 0;
            return (code, ext);
        }
        return (0, 0);
    }

    public static bool IsBusy(Exception ex)
    {
        var (code, _) = SqliteCodes(ex);
        return code is 5 or 6; // SQLITE_BUSY / SQLITE_LOCKED
    }

    public static bool IsUniqueViolation(Exception ex)
    {
        var (code, ext) = SqliteCodes(ex);
        if (code != 19) return false;
        if (ext is 2067 or 1555) return true; // unique index / primary key
        // 1811 is RAISE(ABORT) from ANY trigger (overlap guards, append-only
        // guards, injected audit failures...). Only the overlap guards are a
        // booking conflict; other aborts must surface as real failures, never
        // be swallowed as a 409 (that hid audit-insert failures).
        if (ext != 1811) return false;
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e.Message.Contains("appointment_overlap", StringComparison.Ordinal))
                return true;
        return false;
    }

    public static bool IsConstraintViolation(Exception ex) => SqliteCodes(ex).Code == 19;

    public static bool IsConcurrency(Exception ex) =>
        ex.GetType().Name == "DbUpdateConcurrencyException";

    /// <summary>Retryable transient conflict: busy/locked or optimistic-concurrency.</summary>
    public static bool IsTransientConflict(Exception ex) => IsBusy(ex) || IsConcurrency(ex);
}
