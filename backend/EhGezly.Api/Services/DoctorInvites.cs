using System.Security.Cryptography;
using System.Text;

namespace EhGezly.Api.Services;

/// Secret one-time doctor invite tokens. The raw token exists only in the
/// link the admin copies; the database stores its SHA-256 hash.
public static class DoctorInvites
{
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim())))
            .ToLowerInvariant();

    public static string StatusOf(Models.DoctorInvite invite, DateTime nowUtc) =>
        invite.UsedAtUtc is not null ? "Used"
        : invite.RevokedAtUtc is not null ? "Revoked"
        : invite.ExpiresAtUtc <= nowUtc ? "Expired"
        : "Active";
}
