using EhGezly.Api.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace EhGezly.Tests;

public class MigrationTests
{
    private const string Baseline = "20261219110358_Round3Baseline";
    private const string Round4 = "20261219143408_Round4Notifications";
    private const string Round5 = "20261219205607_Round5APaymentArchitecture";
    private const string Round6 = "20261221200522_Round6AClinicQueues";
    private const string Round6E = "20261222111050_Round6EDisplayAuth";
    private const string Round7A = "20261222155125_Round7ADoctorWorkspace";
    private const string Round7B = "20261223035544_Round7BCaseManagement";
    private static AppDbContext Context(SqliteConnection c) => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(c).Options);

    [Fact]
    public async Task FreshDatabase_MigrationsAloneCreateSchema_SeedIsSeparateAndIdempotent()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync();
        using var db = Context(c);
        Assert.Equal(db.Database.GetMigrations().Count(), (await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true)).Length);
        Assert.Empty(await db.Users.ToListAsync());
        Assert.Empty(await db.AuditLogs.ToListAsync());
        await Seed.RunAsync(db, includeDemoData: true, demoPassword: TestKit.DemoPassword, isDevelopment: true);
        var users = await db.Users.CountAsync();
        var sessions = await db.DoctorSessions.CountAsync();
        await DatabaseMigrator.InitializeAsync(db, false, true);
        Assert.Equal(users, await db.Users.CountAsync());
        Assert.Equal(sessions, await db.DoctorSessions.CountAsync());
        Assert.Empty(await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true));
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'trg_Appointments_NoOverlap_%'";
        Assert.Equal(2L, await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task UnadoptedLegacyDatabase_IsRejectedWithoutChangingRecords()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync();
        using var db = Context(c);
        await db.GetService<IMigrator>().MigrateAsync(Baseline);
        await db.Database.ExecuteSqlRawAsync("INSERT INTO Clinics (Name,Address,IsActive,CreatedAt) VALUES ('legacy','address',1,'2026-01-01'); DROP TABLE __EFMigrationsHistory;");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseMigrator.ApplyPendingMigrationsAsync(db, true));
        Assert.Contains("Refusing", ex.Message);
        Assert.Equal("legacy", await db.Database
            .SqlQueryRaw<string>("SELECT Name AS Value FROM Clinics").SingleAsync());
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public async Task PendingMigration_RequiresExplicitOptIn_ThenPreservesIds()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync();
        using var db = Context(c);
        await db.GetService<IMigrator>().MigrateAsync(Baseline);
        await db.Database.ExecuteSqlRawAsync("INSERT INTO Clinics (ClinicID,Name,Address,IsActive,CreatedAt) VALUES (51,'preserved','address',1,'2026-01-01');");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseMigrator.ApplyPendingMigrationsAsync(db, false));
        Assert.Single(await db.Database.GetAppliedMigrationsAsync());
        Assert.Equal(db.Database.GetMigrations().Skip(1).ToArray(),
            await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true));
        Assert.Equal(51, (await db.Clinics.SingleAsync()).ClinicID);
    }

    [Fact]
    public async Task FailedMigration_DoesNotRecordHistory_RecoveryOnDisposableDatabase()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync();
        using var db = Context(c);
        await db.GetService<IMigrator>().MigrateAsync(Baseline);
        // Inject a conflict only in this disposable database.
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE AuditLogs (Conflict INTEGER);");
        await Assert.ThrowsAsync<SqliteException>(() => DatabaseMigrator.ApplyPendingMigrationsAsync(db, true));
        Assert.Single(await db.Database.GetAppliedMigrationsAsync());
        await db.Database.ExecuteSqlRawAsync("DROP TABLE AuditLogs;");
        Assert.Equal(db.Database.GetMigrations().Skip(1).ToArray(),
            await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true));
        Assert.Empty(await db.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task UnexpectedHistory_IsRejected()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync();
        using var db = Context(c);
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync("INSERT INTO __EFMigrationsHistory VALUES ('unknown','10.0.16');");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseMigrator.ApplyPendingMigrationsAsync(db, true));
        Assert.Contains("Unrecognized", ex.Message);
    }

    [Fact]
    public async Task FileDatabase_PragmasRemainEnabled()
    {
        using var t = new FileTestDb();
        using var db = t.NewContext();
        await db.Database.OpenConnectionAsync();
        using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", await cmd.ExecuteScalarAsync());
        cmd.CommandText = "PRAGMA foreign_keys";
        Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        cmd.CommandText = "PRAGMA busy_timeout";
        Assert.True(Convert.ToInt64(await cmd.ExecuteScalarAsync()) >= 5000);
    }
}
