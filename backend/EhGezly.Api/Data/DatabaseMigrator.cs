using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EhGezly.Api.Data;

/// <summary>
/// Schema management entry point. The schema is owned exclusively by EF Core migrations
/// (Data/Migrations, SQLite provider only). Seeding is data-only and runs only after the
/// schema is verified current. Automatic migration is opt-in per environment (Development
/// defaults to on; every other environment defaults to off and fails fast when migrations
/// are pending). An existing pre-Round-3 database is never baselined blindly: it must pass
/// scripts\adopt-migrations.ps1 first.
///
/// Fix-round hardening:
///  - integrity_check + foreign_key_check run on every startup (drift/corruption fails fast),
///    including when no migrations are pending;
///  - a cross-instance file lock serializes concurrent startups so two API instances cannot
///    migrate/seed simultaneously;
///  - before applying pending migrations to an existing database with tables, an online
///    backup is written via VACUUM INTO to backups/pre-migration-&lt;utc&gt;.db next to the
///    database file; backup failure aborts startup unless Database:SkipPreMigrationBackup=true;
///  - demo seeding requires Development + DemoMode + a configured Demo:Password (no constant).
/// </summary>
public static class DatabaseMigrator
{
    public const string UnsupportedProviderMessage =
        "Schema management uses EF Core migrations generated for the SQLite provider " +
        "(the shipped/default database). Database:Provider='SqlServer' is not supported; " +
        "add and validate a separate SQL Server migration baseline before enabling it.";

    public static void EnsureSupportedProvider(AppDbContext db)
    {
        if (!db.Database.IsSqlite())
            throw new InvalidOperationException(UnsupportedProviderMessage);
    }

    /// <summary>
    /// Verifies the database is current (applying pending migrations only when allowed)
    /// and then runs the data-only seed. Returns the migration ids applied during this call.
    /// Configuration (optional) supplies Demo:Password and Database:SkipPreMigrationBackup;
    /// isDevelopment gates demo seeding. Existing call sites without config/environment keep
    /// compiling and simply never seed demo users (no password available).
    /// </summary>
    public static async Task<string[]> InitializeAsync(
        AppDbContext db, bool migrateOnStartup, bool seedDemoData, CancellationToken ct = default,
        IConfiguration? configuration = null, bool isDevelopment = false)
    {
        using var instanceLock = await AcquireInstanceLockAsync(db, ct);
        var applied = await ApplyPendingMigrationsAsync(db, migrateOnStartup, ct, configuration);
        var demoPassword = configuration?["Demo:Password"]
            ?? Environment.GetEnvironmentVariable("Demo__Password");
        await Seed.RunAsync(db, includeDemoData: seedDemoData, demoPassword: demoPassword,
            isDevelopment: isDevelopment);
        return applied;
    }

    /// <summary>
    /// Applies (when allowed) or verifies EF Core migrations. Never marks a migration applied
    /// without running it, and never attempts the baseline on an unadopted legacy database.
    /// </summary>
    public static async Task<string[]> ApplyPendingMigrationsAsync(
        AppDbContext db, bool allowApply, CancellationToken ct = default,
        IConfiguration? configuration = null)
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

        // Drift/corruption check on every startup, even when fully migrated: a database
        // missing tables or with FK violations must fail fast, not serve traffic.
        if (!fileMissing && appliedBefore.Length > 0)
            await VerifyIntegrityAsync(db, ct);

        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToArray();
        if (pending.Length == 0)
        {
            if (appliedBefore.Length > 0) await EnsureTriggersAsync(db, ct);
            return Array.Empty<string>();
        }

        var hasTables = !fileMissing && await HasApplicationTablesAsync(db, ct);
        if (appliedBefore.Length == 0 && hasTables)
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

        var skipBackup = configuration?.GetValue("Database:SkipPreMigrationBackup", false) ?? false;
        if (hasTables && dataSource is not null && !skipBackup)
            await PreMigrationBackupAsync(db, dataSource, ct);

        await db.Database.MigrateAsync(ct);

        var remaining = (await db.Database.GetPendingMigrationsAsync(ct)).ToArray();
        if (remaining.Length != 0)
            throw new InvalidOperationException(
                "EF Core migrations did not complete; still pending: " + string.Join(", ", remaining));
        await EnsureTriggersAsync(db, ct);
        await VerifyIntegrityAsync(db, ct);
        return pending;
    }


    /// <summary>
    /// (Re)creates the custom SQLite triggers idempotently. EF Core SQLite table rebuilds
    /// (FK/check-constraint changes) drop pre-existing triggers on rebuilt tables and do not
    /// recreate them, so migrations alone cannot guarantee trigger presence after an upgrade
    /// (Round 8 rebuilds Appointments/ClinicalNotes/AppointmentFinancialTerms/
    /// ClinicPaymentPolicies). Running this after migrations are current makes the trigger
    /// set self-healing on every startup. Bodies must stay in sync with the migrations.
    /// </summary>
    public static async Task EnsureTriggersAsync(AppDbContext db, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER IF NOT EXISTS "trg_Appointments_NoOverlap_Insert"
            BEFORE INSERT ON "Appointments"
            WHEN NEW."BookingStatusID" IN (1, 2, 3, 4)
            BEGIN
                SELECT RAISE(ABORT, 'appointment_overlap')
                WHERE EXISTS (
                    SELECT 1 FROM "Appointments" AS a
                    WHERE a."DoctorID" = NEW."DoctorID"
                      AND a."AppointmentDate" = NEW."AppointmentDate"
                      AND a."BookingStatusID" IN (1, 2, 3, 4)
                      AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) < (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER)) + NEW."DurationMinutes"
                      AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) + a."DurationMinutes" > (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER))
                );
            END;
            CREATE TRIGGER IF NOT EXISTS "trg_Appointments_NoOverlap_Update"
            BEFORE UPDATE OF "DoctorID", "AppointmentDate", "AppointmentTime", "DurationMinutes", "BookingStatusID" ON "Appointments"
            WHEN NEW."BookingStatusID" IN (1, 2, 3, 4)
            BEGIN
                SELECT RAISE(ABORT, 'appointment_overlap')
                WHERE EXISTS (
                    SELECT 1 FROM "Appointments" AS a
                    WHERE a."DoctorID" = NEW."DoctorID"
                      AND a."AppointmentDate" = NEW."AppointmentDate"
                      AND a."AppointmentID" <> NEW."AppointmentID"
                      AND a."BookingStatusID" IN (1, 2, 3, 4)
                      AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) < (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER)) + NEW."DurationMinutes"
                      AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) + a."DurationMinutes" > (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER))
                );
            END;
            CREATE TRIGGER IF NOT EXISTS "trg_Appointments_PatientNoOverlap_Insert"
            BEFORE INSERT ON "Appointments"
            WHEN NEW."BookingStatusID" IN (1, 2, 3, 4)
            BEGIN
                SELECT RAISE(ABORT, 'patient_appointment_overlap')
                WHERE EXISTS (
                    SELECT 1 FROM "Appointments" AS a
                    WHERE a."PatientID" = NEW."PatientID"
                      AND a."AppointmentDate" = NEW."AppointmentDate"
                      AND a."BookingStatusID" IN (1, 2, 3, 4)
                      AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) < (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER)) + NEW."DurationMinutes"
                      AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) + a."DurationMinutes" > (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER))
                );
            END;
            CREATE TRIGGER IF NOT EXISTS "trg_Appointments_PatientNoOverlap_Update"
            BEFORE UPDATE OF "PatientID", "AppointmentDate", "AppointmentTime", "DurationMinutes", "BookingStatusID" ON "Appointments"
            WHEN NEW."BookingStatusID" IN (1, 2, 3, 4)
            BEGIN
                SELECT RAISE(ABORT, 'patient_appointment_overlap')
                WHERE EXISTS (
                    SELECT 1 FROM "Appointments" AS a
                    WHERE a."PatientID" = NEW."PatientID"
                      AND a."AppointmentDate" = NEW."AppointmentDate"
                      AND a."AppointmentID" <> NEW."AppointmentID"
                      AND a."BookingStatusID" IN (1, 2, 3, 4)
                      AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) < (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER)) + NEW."DurationMinutes"
                      AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) + a."DurationMinutes" > (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER))
                );
            END;
            CREATE TRIGGER IF NOT EXISTS trg_ClinicalNotes_Finalized_NoUpdate
            BEFORE UPDATE ON ClinicalNotes WHEN OLD.Status = 'Finalized'
            BEGIN SELECT RAISE(ABORT, 'Finalized clinical notes are immutable.'); END;
            CREATE TRIGGER IF NOT EXISTS trg_ClinicalNotes_Finalized_NoDelete
            BEFORE DELETE ON ClinicalNotes WHEN OLD.Status = 'Finalized'
            BEGIN SELECT RAISE(ABORT, 'Finalized clinical notes cannot be deleted.'); END;
            CREATE TRIGGER IF NOT EXISTS trg_ClinicalNoteAddenda_NoUpdate
            BEFORE UPDATE ON ClinicalNoteAddenda
            BEGIN SELECT RAISE(ABORT, 'Clinical note addenda are append-only.'); END;
            CREATE TRIGGER IF NOT EXISTS trg_ClinicalNoteAddenda_NoDelete
            BEFORE DELETE ON ClinicalNoteAddenda
            BEGIN SELECT RAISE(ABORT, 'Clinical note addenda cannot be deleted.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_AuditLogs_NoUpdate" BEFORE UPDATE ON "AuditLogs"
            BEGIN SELECT RAISE(ABORT, 'Audit logs are append-only.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_AuditLogs_NoDelete" BEFORE DELETE ON "AuditLogs"
            BEGIN SELECT RAISE(ABORT, 'Audit logs are append-only.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_CareCaseHistories_NoUpdate" BEFORE UPDATE ON "CareCaseHistories"
            BEGIN SELECT RAISE(ABORT, 'Care case history is append-only.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_CareCaseHistories_NoDelete" BEFORE DELETE ON "CareCaseHistories"
            BEGIN SELECT RAISE(ABORT, 'Care case history is append-only.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_CareFollowUpEvents_NoUpdate" BEFORE UPDATE ON "CareFollowUpEvents"
            BEGIN SELECT RAISE(ABORT, 'Care follow-up events are append-only.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_CareFollowUpEvents_NoDelete" BEFORE DELETE ON "CareFollowUpEvents"
            BEGIN SELECT RAISE(ABORT, 'Care follow-up events are append-only.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_AppointmentFinancialTerms_NoUpdate" BEFORE UPDATE ON "AppointmentFinancialTerms"
            BEGIN SELECT RAISE(ABORT, 'Booking financial terms are immutable.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_AppointmentFinancialTerms_NoDelete" BEFORE DELETE ON "AppointmentFinancialTerms"
            BEGIN SELECT RAISE(ABORT, 'Booking financial terms are immutable.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_ClinicPaymentPolicies_NoDelete" BEFORE DELETE ON "ClinicPaymentPolicies"
            BEGIN SELECT RAISE(ABORT, 'Payment policies are versioned, not deleted.'); END;
            CREATE TRIGGER IF NOT EXISTS "trg_ClinicPaymentPolicies_NoUpdate" BEFORE UPDATE ON "ClinicPaymentPolicies"
            WHEN NOT (OLD."IsActive" = 1 AND NEW."IsActive" = 0
                AND NEW."Id" IS OLD."Id" AND NEW."ClinicID" IS OLD."ClinicID"
                AND NEW."CollectionModel" IS OLD."CollectionModel"
                AND NEW."DepositCalculationType" IS OLD."DepositCalculationType"
                AND NEW."FixedDepositMinor" IS OLD."FixedDepositMinor"
                AND NEW."DepositPercentageBasisPoints" IS OLD."DepositPercentageBasisPoints"
                AND NEW."Currency" IS OLD."Currency"
                AND NEW."CashBookingEnabled" IS OLD."CashBookingEnabled"
                AND NEW."OnlineBookingEnabled" IS OLD."OnlineBookingEnabled"
                AND NEW."Version" IS OLD."Version" AND NEW."CreatedAtUtc" IS OLD."CreatedAtUtc")
            BEGIN SELECT RAISE(ABORT, 'Payment policies are versioned, not edited.'); END;
            """, ct);
    }

    /// <summary>Online, WAL-consistent backup via VACUUM INTO before pending migrations run.
    /// Any failure aborts startup (unless explicitly skipped via configuration).</summary>
    public static async Task<string> PreMigrationBackupAsync(
        AppDbContext db, string dataSource, CancellationToken ct = default)
    {
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dataSource))!, "backups");
        Directory.CreateDirectory(dir);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ");
        var dest = Path.Combine(dir, $"pre-migration-{stamp}.db");
        var suffix = 0;
        while (File.Exists(dest))
            dest = Path.Combine(dir, $"pre-migration-{stamp}-{++suffix}.db");
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "VACUUM INTO $dest";
            var param = cmd.CreateParameter();
            param.ParameterName = "$dest";
            param.Value = dest;
            cmd.Parameters.Add(param);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(dest)) File.Delete(dest); } catch { /* best effort */ }
            throw new InvalidOperationException(
                $"Pre-migration backup to '{dest}' failed; refusing to migrate without a recovery point. " +
                "Fix the backup destination or set Database:SkipPreMigrationBackup=true explicitly.", ex);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return dest;
    }

    private static async Task VerifyIntegrityAsync(AppDbContext db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check";
            var integrity = Convert.ToString(await cmd.ExecuteScalarAsync(ct));
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"SQLite integrity_check failed ({integrity}). Refusing to start on a corrupt database; restore from a verified backup.");
            cmd.CommandText = "PRAGMA foreign_key_check";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
                throw new InvalidOperationException(
                    "SQLite foreign_key_check reported violations. Refusing to start; inspect the database and restore/repair before serving traffic.");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>Best-effort cross-instance startup lock: an exclusively-held lock file next to
    /// the database. In-memory/URI databases skip it. Waits up to 60s for a peer instance.</summary>
    private static async Task<IDisposable?> AcquireInstanceLockAsync(AppDbContext db, CancellationToken ct)
    {
        var dataSource = GetDataSourcePath(db);
        if (dataSource is null) return null;
        var dir = Path.GetDirectoryName(Path.GetFullPath(dataSource));
        if (dir is not null) Directory.CreateDirectory(dir);
        var lockPath = Path.GetFullPath(dataSource) + ".startup.lock";
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, ct);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException(
                    $"Another EhGezly instance appears to be migrating/seeding '{dataSource}' " +
                    $"(startup lock '{lockPath}' held for over 60s). Refusing to race it.", ex);
            }
        }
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
