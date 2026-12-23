using System.Security.Cryptography;
using System.Text;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// Shares the existing HMAC reset-token format between HTTP reset handling and email dispatch.
/// Tokens are generated only at dispatch time or in the Development demo response; they are never
/// persisted in the outbox, audit data, or logs.
/// </summary>
public sealed class PasswordResetService(IConfiguration configuration, TimeProvider? clock = null)
{
    public const int TokenLifetimeMinutes = 30;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        s = (s.Length % 4) switch { 2 => s + "==", 3 => s + "=", _ => s };
        return Convert.FromBase64String(s);
    }

    // B-20: reset tokens use a separate key. PasswordReset:Key wins; otherwise derive
    // from the JWT key via HMAC with a purpose label (documented fallback).
    private byte[] ResetKey()
    {
        var configured = configuration["PasswordReset:Key"];
        if (!string.IsNullOrWhiteSpace(configured)) return AuthCookies.KeyBytes(configured.Trim());
        using var hmac = new HMACSHA256(AuthCookies.JwtKeyBytes(configuration));
        return hmac.ComputeHash(Encoding.UTF8.GetBytes("ehgezly-password-reset-v1"));
    }

    private byte[] PurposeKey(string purpose)
    {
        using var hmac = new HMACSHA256(ResetKey());
        return hmac.ComputeHash(Encoding.UTF8.GetBytes("ehgezly-" + purpose + "-v1"));
    }

    private static string Fingerprint(User user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.PasswordHash)))[..16];

    public DateTime ExpiresAtUtc(DateTime issuedAtUtc) =>
        NormalizeIssuedAtUtc(issuedAtUtc).AddMinutes(TokenLifetimeMinutes);

    public static DateTime NormalizeIssuedAtUtc(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
        return utc;
    }

    public string CreateToken(User user, DateTime issuedAtUtc)
    {
        var issued = NormalizeIssuedAtUtc(issuedAtUtc);
        var expires = ExpiresAtUtc(issued);
        var payload = $"{user.UserID}|{issued.Ticks}|{expires.Ticks}|{Fingerprint(user)}";
        var data = Base64Url(Encoding.UTF8.GetBytes(payload));
        using var hmac = new HMACSHA256(ResetKey());
        return $"{data}.{Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(data)))}";
    }

    public async Task<(User? User, string? Error)> ValidateAsync(AppDbContext db, string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 2) return (null, "رمز إعادة التعيين غير صالح");
            using var hmac = new HMACSHA256(ResetKey());
            var expected = hmac.ComputeHash(Encoding.UTF8.GetBytes(parts[0]));
            var actual = FromBase64Url(parts[1]);
            if (!CryptographicOperations.FixedTimeEquals(expected, actual))
                return (null, "رمز إعادة التعيين غير صالح");

            var fields = Encoding.UTF8.GetString(FromBase64Url(parts[0])).Split('|');
            if (fields.Length != 4 || !int.TryParse(fields[0], out var userId) ||
                !long.TryParse(fields[1], out var issuedTicks) || !long.TryParse(fields[2], out var expiresTicks))
                return (null, "رمز إعادة التعيين غير صالح");
            var issued = new DateTime(issuedTicks, DateTimeKind.Utc);
            var expires = new DateTime(expiresTicks, DateTimeKind.Utc);
            if (_clock.GetUtcNow().UtcDateTime > expires)
                return (null, "انتهت صلاحية رمز إعادة التعيين، اطلب رمزاً جديداً");

            var user = await db.Users.FirstOrDefaultAsync(x => x.UserID == userId);
            if (user is null || !user.IsActive || user.PasswordResetIssuedAtUtc is null ||
                NormalizeIssuedAtUtc(user.PasswordResetIssuedAtUtc.Value) != NormalizeIssuedAtUtc(issued) ||
                Fingerprint(user) != fields[3])
                return (null, "رمز إعادة التعيين غير صالح أو تم استخدامه بالفعل");
            return (user, null);
        }
        catch (FormatException)
        {
            return (null, "رمز إعادة التعيين غير صالح");
        }
        catch (ArgumentOutOfRangeException)
        {
            return (null, "رمز إعادة التعيين غير صالح");
        }
    }

    /// <summary>Email-verification token (B-19): purpose-separated HMAC, bound to
    /// EmailVerificationIssuedAtUtc; 24h lifetime.</summary>
    public string CreateEmailVerificationToken(User user, DateTime issuedAtUtc)
    {
        var issued = NormalizeIssuedAtUtc(issuedAtUtc);
        var payload = $"{user.UserID}|{issued.Ticks}|{issued.AddHours(24).Ticks}|verify";
        var data = Base64Url(Encoding.UTF8.GetBytes(payload));
        using var hmac = new HMACSHA256(PurposeKey("email-verify"));
        return $"{data}.{Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(data)))}";
    }

    public async Task<User?> ValidateEmailVerificationAsync(AppDbContext db, string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 2) return null;
            using var hmac = new HMACSHA256(PurposeKey("email-verify"));
            var expected = hmac.ComputeHash(Encoding.UTF8.GetBytes(parts[0]));
            if (!CryptographicOperations.FixedTimeEquals(expected, FromBase64Url(parts[1]))) return null;
            var fields = Encoding.UTF8.GetString(FromBase64Url(parts[0])).Split('|');
            if (fields.Length != 4 || fields[3] != "verify" ||
                !int.TryParse(fields[0], out var userId) ||
                !long.TryParse(fields[1], out var issuedTicks) ||
                !long.TryParse(fields[2], out var expiresTicks)) return null;
            if (_clock.GetUtcNow().UtcDateTime > new DateTime(expiresTicks, DateTimeKind.Utc)) return null;
            var user = await db.Users.FirstOrDefaultAsync(x => x.UserID == userId);
            if (user is null || !user.IsActive || user.EmailVerificationIssuedAtUtc is null ||
                NormalizeIssuedAtUtc(user.EmailVerificationIssuedAtUtc.Value).Ticks != issuedTicks)
                return null;
            return user;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException) { return null; }
    }

    public string BuildResetUrl(string token, string language, string? publicBaseUrl = null)
    {
        var baseUrl = publicBaseUrl ?? configuration["Email:PublicBaseUrl"] ?? "http://localhost:5080";
        baseUrl = baseUrl.TrimEnd('/');
        var route = language == "en" ? "/reset-password" : "/reset-password";
        return $"{baseUrl}{route}#token={Uri.EscapeDataString(token)}";
    }
}
