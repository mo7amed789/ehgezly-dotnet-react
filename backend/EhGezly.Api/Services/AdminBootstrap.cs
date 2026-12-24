using System.Net.Mail;
using System.Text.Json;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// Safe, idempotent first PlatformAdmin provisioning. Credentials come only from environment
/// variables. Passwords are never written to arguments, output, audit rows, or logs.
/// </summary>
public static class AdminBootstrap
{
    public const string AuditAction = "admin.bootstrapped";

    public static string? ValidatePassword(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length is < 14 or > 256)
            return "Password must be 14 to 256 characters.";
        if (!password.Any(char.IsUpper) || !password.Any(char.IsLower) ||
            !password.Any(char.IsDigit) || !password.Any(c => !char.IsLetterOrDigit(c)))
            return "Password must contain upper-case, lower-case, digit, and symbol characters.";
        return PasswordPolicy.Validate(password, null);
    }

    public static async Task<(bool Created, int UserId)> EnsureAdminAsync(AppDbContext db,
        string? emailInput, string? password, string? fullNameInput, string? phoneInput,
        CancellationToken ct = default)
    {
        // Existing active admin: no-op before credential validation, so a missing
        // env var never crashes an already-provisioned deployment.
        if (await db.UserRoles.AnyAsync(ur => ur.Role.RoleName == "PlatformAdmin", ct))
            return (false, 0); // bootstrap is one-time ever, even if admins later disabled
        var email = IdentityNormalize.Email(emailInput);
        var fullName = fullNameInput?.Trim();
        var phone = IdentityNormalize.Phone(phoneInput);
        if (string.IsNullOrWhiteSpace(email) || !MailAddress.TryCreate(email, out var parsed) ||
            !string.Equals(parsed.Address, email, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(fullName) || fullName.Length is < 2 or > 160 ||
            phone is null || ValidatePassword(password) is not null)
            throw new InvalidOperationException(
                "Admin bootstrap requires EHGEZLY_BOOTSTRAP_ADMIN_EMAIL/NAME/PHONE and a strong EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD (14+ chars with upper, lower, digit, symbol).");

        if (await db.Users.AnyAsync(u => u.NormalizedEmail == email || u.NormalizedPhone == phone, ct))
            throw new InvalidOperationException("Bootstrap admin email already belongs to a non-admin account; resolve manually.");
        var role = await db.Roles.SingleOrDefaultAsync(r => r.RoleName == "PlatformAdmin", ct)
            ?? throw new InvalidOperationException("PlatformAdmin role is missing from the database.");

        var user = new User
        {
            FullName = fullName, Email = email, Phone = phone, IsActive = true,
            NormalizedEmail = email, NormalizedPhone = phone!,
            SecurityStamp = AuthCookies.NewStamp(), MustChangePassword = true,
            PhoneConfirmed = true
        };
        user.PasswordHash = new PasswordHasher<User>().HashPassword(user, password!);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Re-check inside the write transaction: two concurrent bootstraps race here.
        if (await db.UserRoles.AnyAsync(ur => ur.Role.RoleName == "PlatformAdmin" && ur.User.IsActive, ct))
            return (false, 0);
        db.Users.Add(user);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            await transaction.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            if (await db.UserRoles.AnyAsync(ur => ur.Role.RoleName == "PlatformAdmin" && ur.User.IsActive, ct))
                return (false, 0);
            throw new InvalidOperationException("Bootstrap admin email/phone already belongs to another account; resolve manually.");
        }
        db.UserRoles.Add(new UserRole { UserID = user.UserID, RoleID = role.RoleID });
        db.AuditLogs.Add(new AuditLog
        {
            ActorRole = "System", Action = AuditAction, EntityType = "User", EntityId = user.UserID.ToString(),
            Outcome = "Success", CorrelationId = Guid.NewGuid().ToString("N"), DetailsJson = "{}"
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (true, user.UserID);
    }

    /// <summary>CLI entry point: dotnet EhGezly.Api.dll --bootstrap-admin (env only, pending migrations refused).</summary>
    public static async Task<int> RunCliAsync()
    {
        try
        {
            var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
            if (string.IsNullOrWhiteSpace(connection))
                throw new InvalidOperationException("ConnectionStrings__Default must be set in the environment.");
            var provider = Environment.GetEnvironmentVariable("Database__Provider") ?? "Sqlite";
            if (!provider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Admin bootstrap CLI supports SQLite only.");
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection).AddInterceptors(new SqlitePragmaInterceptor()).Options;
            await using var db = new AppDbContext(options);
            await DatabaseMigrator.ApplyPendingMigrationsAsync(db, allowApply: false);
            // Reference rows (roles, statuses, specializations) only; demo accounts/data are never seeded.
            await Seed.RunAsync(db, includeDemoData: false);
            var result = await EnsureAdminAsync(db,
                Environment.GetEnvironmentVariable("EHGEZLY_BOOTSTRAP_ADMIN_EMAIL"),
                Environment.GetEnvironmentVariable("EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD"),
                Environment.GetEnvironmentVariable("EHGEZLY_BOOTSTRAP_ADMIN_NAME"),
                Environment.GetEnvironmentVariable("EHGEZLY_BOOTSTRAP_ADMIN_PHONE"));
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok = true,
                created = result.Created,
                status = result.Created ? "created" : "already_exists",
                userId = result.Created ? (int?)result.UserId : null
            }));
            return 0;
        }
        catch (Exception ex)
        {
            // Sanitized: never echo environment values, passwords, connection strings, or stack traces.
            Console.Error.WriteLine(JsonSerializer.Serialize(new
            {
                ok = false,
                error = "admin_bootstrap_failed",
                reason = ex is InvalidOperationException ? ex.Message : ex.GetType().Name
            }));
            return 1;
        }
    }
}
