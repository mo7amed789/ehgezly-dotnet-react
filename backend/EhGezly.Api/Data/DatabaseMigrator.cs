using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Data;

/// <summary>
/// Round 3 Task C schema management entry point.
/// The schema is owned exclusively by EF Core migrations (Data/Migrations). Seeding is data-only
/// and runs only after the schema is verified current. Automatic migration is opt-in per
/// environment (Development defaults to on; every other environment defaults to off and fails
/// fast when migrations are pending). An existing pre-Round-3 database is never baselined
/// blindly: it must pass scripts\adopt-migrations.ps1 first.
/// </summary>
public static class DatabaseMigrator
{
    public const string UnsupportedProviderMessage =
        "Round 3 schema management uses EF Core migrations generated for the SQLite provider " +
        "(the shipped/default database). Database:Provider='SqlServer' is not covered by the Round 3 " +
        "SQLite migration baseline; add and validate a separate SQL Server migration baseline before enabling it.";

    public static void EnsureSupportedProvider(AppDbContext db)
    {
        if (!db.Database.IsSqlite())
            throw new InvalidOperationException(UnsupportedProviderMessage);
    }

    /// <summary>
    /// Verifies the database is current (applying pending migrations only when allowApply is true)
    /// and then runs the data-only seed. Returns the migration ids applied during this call.
    /// </summary>
    public static async Task<string[]> InitializeAsync(
        AppDbContext db, bool migrateOnStartup, bool seedDemoData, CancellationToken ct = default)
    {
        var applied = await ApplyPendingMigrationsAsync(db, migrateOnStartup, ct);
        await Seed.RunAsync(db, seedDemoData);
        return applied;
    }

    /// <summary>
    /// Applies (when allowed) or verifies EF Core migrations. Never marks a migration applied
    /// without running it, and never attempts the baseline on an unadopted legacy database.
    /// </summary>
    public static async Task<string[]> ApplyPendingMigrationsAsync(
        AppDbContext db, bool allowApply, CancellationToken ct = default)
    {
        EnsureSupportedProvider(db);

        var dataSource = GetDataSourcePath(db);
        var fileMissing = dataSource is not null && !File.Exists(dataSource);
        if (fileMissing && !allowApply)
            throw new InvalidOperationException(
                $"SQLite database file '{dataSource}' does not exist and applying migrations is disabled " +
                "(Database:MigrateOnStartup=false outside Development). Create/migrate it explicitly with " +
                $"scripts\\migrate-db.ps1 -Db \"{dataSource}\" before starting the API.");

        var appliedBefore = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var known = db.Database.GetMigrations().ToArray();
        if (appliedBefore.Except(known).Any()
            || !appliedBefore.SequenceEqual(known.Take(appliedBefore.Length)))
            throw new InvalidOperationException("Unrecognized or non-contiguous migration history. Refusing to migrate; inspect the database and application version.");
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToArray();
        if (pending.Length == 0) return Array.Empty<string>();

        if (appliedBefore.Length == 0 && !fileMissing && await HasApplicationTablesAsync(db, ct))
            throw new InvalidOperationException(
                "This database contains application tables but has no EF Core migration history " +
                "(pre-Round-3 ad-hoc schema). Refusing to apply the baseline migration blindly. " +
                "Take a verified backup, stop the API, and run scripts\\adopt-migrations.ps1 against it " +
                "to validate schema equivalence and record the baseline; then apply pending migrations.");

        if (!allowApply)
            throw new InvalidOperationException(
                $"The database has pending EF Core migrations ({string.Join(", ", pending)}). " +
                "Applying migrations on startup is disabled (Database:MigrateOnStartup=false outside Development). " +
                "Run scripts\\migrate-db.ps1 (or `dotnet ef database update`) explicitly before starting the API.");

        await db.Database.MigrateAsync(ct);

        var remaining = (await db.Database.GetPendingMigrationsAsync(ct)).ToArray();
        if (remaining.Length != 0)
            throw new InvalidOperationException(
                "EF Core migrations did not complete; still pending: " + string.Join(", ", remaining));
        return pending;
    }

    private static string? GetDataSourcePath(AppDbContext db)
    {
        var cs = db.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(cs)) return null;
        try
        {
            var b = new SqliteConnectionStringBuilder(cs);
            if (b.Mode == SqliteOpenMode.Memory || string.IsNullOrEmpty(b.DataSource) || b.DataSource == ":memory:")
                return null;
            // URI-style data sources (file:...) and shared in-memory names are not checked on disk.
            if (b.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
            return Path.GetFullPath(b.DataSource);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> HasApplicationTablesAsync(AppDbContext db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' " +
                "AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EF%'";
            var value = await cmd.ExecuteScalarAsync(ct);
            return Convert.ToInt64(value) > 0;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
