using System.Security.Cryptography;
using System.Text;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// Manual password-reset links (there is no email sending in this product).
/// A PlatformAdmin generates a link for any non-admin account, or a
/// Receptionist for a patient of their clinics, and hands it over personally.
/// The token is 32 random bytes; only its SHA-256 hash is stored, it expires
/// after 2 hours, it works exactly once, and generating a new link revokes
/// every older live link for the same user.
/// </summary>
public static class PasswordResetLinks
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);

    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim())))
            .ToLowerInvariant();

    /// <summary>
    /// Revokes older live links and stores the new one in the caller's
    /// DbContext (not saved, so the caller can commit the audit row in the
    /// same SaveChanges/transaction). Returns the raw token — shown once.
    /// </summary>
    public static async Task<(PasswordResetLink Link, string Token)> CreateAsync(
        AppDbContext db, int targetUserId, int createdByUserId, DateTime nowUtc)
    {
        await db.PasswordResetLinks
            .Where(l => l.UserID == targetUserId && l.UsedAtUtc == null && l.RevokedAtUtc == null)
            .ExecuteUpdateAsync(set => set.SetProperty(l => l.RevokedAtUtc, nowUtc));
        var token = NewToken();
        var link = new PasswordResetLink
        {
            UserID = targetUserId,
            TokenHash = Hash(token),
            ExpiresAtUtc = nowUtc.Add(Lifetime),
            CreatedByUserID = createdByUserId,
            CreatedAtUtc = nowUtc
        };
        db.PasswordResetLinks.Add(link);
        return (link, token);
    }

    /// <summary>Revokes every live link for a user (password change, deactivation).</summary>
    public static Task RevokeAllAsync(AppDbContext db, int userId, DateTime nowUtc) =>
        db.PasswordResetLinks
            .Where(l => l.UserID == userId && l.UsedAtUtc == null && l.RevokedAtUtc == null)
            .ExecuteUpdateAsync(set => set.SetProperty(l => l.RevokedAtUtc, nowUtc));
}
