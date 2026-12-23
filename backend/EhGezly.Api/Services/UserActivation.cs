using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>B-10: single guard for deactivating a USER account (self + last
/// PlatformAdmin), used by every admin path. Role-record toggles (Doctor/
/// Receptionist rows) deliberately do not touch User.IsActive, so reactivating
/// a role can never silently undo a security deactivation of the account.
/// Callers must run this inside a write transaction and re-read state there.</summary>
public static class UserActivation
{
    /// <returns>null when deactivation is allowed, else an Arabic error message.</returns>
    public static async Task<string?> GuardDeactivateAsync(AppDbContext db, int actorUserId, User target)
    {
        if (target.UserID == actorUserId)
            return "لا يمكنك تعطيل حسابك الحالي";
        var isAdmin = await db.UserRoles.AnyAsync(ur =>
            ur.UserID == target.UserID && ur.Role.RoleName == "PlatformAdmin");
        if (isAdmin && target.IsActive)
        {
            // N-06: take SQLite's write lock BEFORE counting (same-value touch
            // of the active-admin rows inside the caller's transaction), so two
            // admins deactivating each other serialize: the second count runs
            // only after the first deactivation commits and sees the true total.
            // Callers should also touch before their first read in the
            // transaction (see AdminExtrasController.SetUserActive), otherwise
            // the stale read snapshot can turn the touch into SQLITE_BUSY_SNAPSHOT.
            await db.Users.Where(u => u.IsActive &&
                    u.UserRoles.Any(ur => ur.Role.RoleName == "PlatformAdmin"))
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.UpdatedAt, u => u.UpdatedAt));
            var activeAdmins = await db.Users.CountAsync(u => u.IsActive &&
                u.UserRoles.Any(ur => ur.Role.RoleName == "PlatformAdmin"));
            if (activeAdmins <= 1)
                return "يجب أن يبقى مدير منصة نشط واحد على الأقل";
        }
        return null;
    }

    /// <summary>Apply account activation change + revoke existing sessions (B-02).</summary>
    public static void Apply(User user, bool isActive)
    {
        user.IsActive = isActive;
        user.SecurityStamp = AuthCookies.NewStamp();
        user.UpdatedAt = DateTime.UtcNow;
    }
}
