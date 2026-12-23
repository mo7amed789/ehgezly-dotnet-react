using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>Regression tests for the 2026-12-23 fix round (data layer + auth/payment contracts).</summary>
public class FixRegressionTests
{
    private static async Task<int> BookCashAsync(AppDbContext db, int startMinutes = 10 * 60)
    {
        var date = CairoTime.Today.AddDays(1);
        var sid = await db.DoctorSessions.AsNoTracking()
            .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date && s.IsActive)
            .Select(s => s.SessionID).FirstAsync();
        var (st, body) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid, StartMinutes = startMinutes, PatientID = PatientSelfId }));
        Assert.Equal(200, st);
        return body!.Value.GetProperty("id").GetInt32();
    }

    [Fact]
    public async Task Seed_DefaultsToNoDemo_AndDemoRequiresDevelopmentAndPassword()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync();
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(c).Options);
        await db.Database.MigrateAsync();

        await Seed.RunAsync(db); // defaults: reference data only
        Assert.True(await db.Roles.AnyAsync());
        Assert.Empty(await db.Users.ToListAsync());
        Assert.Empty(await db.Clinics.ToListAsync());
        Assert.Empty(await db.DoctorSessions.ToListAsync()); // no invented default schedules

        await Seed.RunAsync(db, includeDemoData: true, demoPassword: TestKit.DemoPassword, isDevelopment: false);
        Assert.Empty(await db.Users.ToListAsync()); // refused outside Development

        await Seed.RunAsync(db, includeDemoData: true, demoPassword: null, isDevelopment: true);
        Assert.Empty(await db.Users.ToListAsync()); // no configured password -> no demo users

        await Seed.RunAsync(db, includeDemoData: true, demoPassword: TestKit.DemoPassword, isDevelopment: true);
        Assert.NotEmpty(await db.Users.ToListAsync());
        Assert.NotEmpty(await db.DoctorSessions.ToListAsync());
        // Normalized keys populated by SaveChanges preparation.
        Assert.All(await db.Users.ToListAsync(), u =>
        {
            Assert.Equal(u.Email.ToLowerInvariant(), u.NormalizedEmail);
            Assert.StartsWith("+20", u.NormalizedPhone);
            Assert.False(string.IsNullOrWhiteSpace(u.SecurityStamp));
        });
    }

    [Fact]
    public async Task Seed_LookupUpsertRepairsPartialState_AndRejectsDrift()
    {
        using var t = new TestDb();
        var db = t.Db;
        var status = await db.BookingStatuses.SingleAsync(x => x.BookingStatusID == Lookup.NoShow);
        db.BookingStatuses.Remove(status);
        await db.SaveChangesAsync();
        await Seed.RunAsync(db); // per-table upsert repairs the missing lookup
        Assert.True(await db.BookingStatuses.AnyAsync(x => x.BookingStatusID == Lookup.NoShow));

        var role = await db.Roles.SingleAsync(x => x.RoleID == Lookup.RoleDoctor);
        role.RoleName = "Physician";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Seed.RunAsync(db));
    }

    [Fact]
    public void Seed_HasNoDemoPasswordConstant()
    {
        Assert.Null(typeof(Seed).GetField("DemoPassword",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));
    }

    [Fact]
    public async Task AdminCreate_RequiresExplicitPassword_AndSetsMustChangePassword()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (noPw, _) = await Result(await AdminExtras(db).AddReceptionist(new ReceptionistDto
        {
            FullName = "بدون كلمة", Email = "nopw@ehgezly.test", Phone = "01033334444", ClinicID = Clinic1
        }));
        Assert.Equal(400, noPw);

        var (created, body) = await Result(await AdminExtras(db).AddReceptionist(new ReceptionistDto
        {
            FullName = "بكلمة صريحة", Email = "withpw@ehgezly.test", Phone = "01033335555",
            Password = "Explicit!Pass2026", ClinicID = Clinic1
        }));
        Assert.Equal(200, created);
        var user = await db.Users.SingleAsync(u => u.Email == "withpw@ehgezly.test");
        Assert.True(user.MustChangePassword);
    }

    [Fact]
    public async Task NormalizedEmailAndPhone_AreUniqueAcrossFormats()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (st, _) = await Result(await Auth(db).Register(new RegisterDto
        {
            FullName = "مستخدم جديد", Email = "New@Example.test", Phone = "01099998888",
            Password = "Register!Pass2026"
        }));
        Assert.Equal(200, st);
        var (dupEmail, _) = await Result(await Auth(db).Register(new RegisterDto
        {
            FullName = "مكرر", Email = " new@example.TEST ", Phone = "01099997777",
            Password = "Register!Pass2026"
        }));
        Assert.Equal(409, dupEmail);
        var (dupPhone, _) = await Result(await Auth(db).Register(new RegisterDto
        {
            FullName = "مكرر هاتف", Email = "other@example.test", Phone = "+20 109 999 8888",
            Password = "Register!Pass2026"
        }));
        Assert.Equal(409, dupPhone);

        // DB-level guard: a direct insert bypassing controller checks still fails.
        db.Users.Add(new User
        {
            FullName = "direct", Email = "NEW@example.test", Phone = "01011110000", PasswordHash = "x"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task CascadeDelete_IsRestrictedForHistoricalRows()
    {
        using var t = new TestDb();
        var db = t.Db;
        // Raw SQL: EF's client-side severed-association guard would mask the DB-level
        // Restrict FK this test exists to prove.
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "DELETE FROM Clinics WHERE ClinicID = {0}", Clinic1));

        var apptId = await BookCashAsync(db);
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "DELETE FROM Patients WHERE PatientID = {0}", PatientSelfId));
        Assert.True(await db.Appointments.AnyAsync(a => a.AppointmentID == apptId));
    }

    [Fact]
    public async Task UniqueSession_AndMoneyChecks_AreEnforcedByDatabase()
    {
        using var t = new TestDb();
        var db = t.Db;
        var session = await db.DoctorSessions.AsNoTracking().FirstAsync();
        db.DoctorSessions.Add(new DoctorSession
        {
            DoctorID = session.DoctorID, ClinicID = session.ClinicID, SessionDate = session.SessionDate,
            StartTime = session.StartTime, EndTime = session.EndTime, IsActive = true
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        var apptId = await BookCashAsync(db);
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Payments (AppointmentID, PaymentMethodID, PaymentStatusID, Purpose, Amount, RefundedAmount, CreatedAt) " +
            "VALUES ({0}, 1, 2, 'FullPayment', '-5.0', '0', '2026-01-01')", apptId));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Payments (AppointmentID, PaymentMethodID, PaymentStatusID, Purpose, Amount, RefundedAmount, CreatedAt) " +
            "VALUES ({0}, 1, 2, 'FullPayment', '100.0', '150.0', '2026-01-01')", apptId));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Payments (AppointmentID, PaymentMethodID, PaymentStatusID, Purpose, Amount, RefundedAmount, CreatedAt) " +
            "VALUES ({0}, 1, 2, 'BogusPurpose', '100.0', '0', '2026-01-01')", apptId));
    }

    [Fact]
    public async Task ConcurrencyToken_RejectsLostUpdate_AndVersionIncrements()
    {
        using var t = new FileTestDb();
        int apptId;
        await using (var db = t.NewContext()) apptId = await BookCashAsync(db);
        await using var first = t.NewContext();
        await using var second = t.NewContext();
        var a = await first.Appointments.SingleAsync(x => x.AppointmentID == apptId);
        var b = await second.Appointments.SingleAsync(x => x.AppointmentID == apptId);
        var versionBefore = a.Version;
        a.Notes = "first writer";
        await first.SaveChangesAsync();
        Assert.Equal(versionBefore + 1, a.Version);
        b.Notes = "stale writer";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    [Fact]
    public async Task Lockout_AfterFiveFailures_Returns429()
    {
        using var t = new TestDb();
        var db = t.Db;
        for (var i = 0; i < 5; i++)
        {
            var (st, _) = await Result(await Auth(db).Login(new LoginDto
            { Email = "patient@ehgezly.local", Password = "Wrong!Password2026" }));
            Assert.Equal(401, st);
        }
        var (locked, body) = await Result(await Auth(db).Login(new LoginDto
        { Email = "patient@ehgezly.local", Password = TestKit.DemoPassword }));
        Assert.Equal(429, locked);
        Assert.Equal("account_locked", body!.Value.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RefundAndPayOnline_RequireIdempotencyKey_ReplayIsSafe_ProviderReferencePreserved()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(1);
        var sid = await db.DoctorSessions.AsNoTracking()
            .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date && s.IsActive)
            .Select(s => s.SessionID).FirstAsync();
        var (booked, bb) = await Result(await Appointments(db, PatientUserId, "Patient").Book(new BookDto
        {
            SessionID = sid, StartMinutes = 12 * 60, PatientID = PatientSelfId,
            PaymentMethod = "Online", IdempotencyKey = "book-key-regression-1"
        }));
        Assert.Equal(200, booked);
        var apptId = bb!.Value.GetProperty("id").GetInt32();

        // Booking replay with the same key returns the same appointment.
        var (replay, rb) = await Result(await Appointments(db, PatientUserId, "Patient").Book(new BookDto
        {
            SessionID = sid, StartMinutes = 12 * 60, PatientID = PatientSelfId,
            PaymentMethod = "Online", IdempotencyKey = "book-key-regression-1"
        }));
        Assert.Equal(200, replay);
        Assert.Equal(apptId, rb!.Value.GetProperty("id").GetInt32());

        var (noKey, _) = await Result(await Appointments(db, PatientUserId, "Patient")
            .PayOnline(apptId, new PayOnlineDto()));
        Assert.Equal(400, noKey);

        var (paid, _) = await Result(await Appointments(db, PatientUserId, "Patient")
            .PayOnline(apptId, new PayOnlineDto { IdempotencyKey = "pay-key-regression-1" }));
        Assert.Equal(200, paid);
        var payment = await db.Payments.AsNoTracking()
            .SingleAsync(p => p.AppointmentID == apptId && p.PaymentStatusID == Lookup.PayPaid);
        Assert.False(string.IsNullOrWhiteSpace(payment.TransactionReference));
        Assert.NotEqual("pay-key-regression-1", payment.TransactionReference);

        var (refundNoKey, _) = await Result(await AdminPayments(db)
            .Refund(payment.PaymentID, new RefundDto { Amount = 10m }));
        Assert.Equal(400, refundNoKey);

        var (r1, _) = await Result(await AdminPayments(db).Refund(payment.PaymentID,
            new RefundDto { Amount = 10m, IdempotencyKey = "refund-key-regression-1" }));
        Assert.Equal(200, r1);
        var (r2, _) = await Result(await AdminPayments(db).Refund(payment.PaymentID,
            new RefundDto { Amount = 10m, IdempotencyKey = "refund-key-regression-1" }));
        Assert.Equal(200, r2); // replay, not a second refund
        Assert.Equal(1, await db.PaymentRefunds.CountAsync(r => r.PaymentID == payment.PaymentID));
    }

    [Fact]
    public async Task AppendOnlyHistory_AndFinalizedNoteGuard_AreConsistent()
    {
        using var t = new TestDb();
        var db = t.Db;
        var apptId = await BookCashAsync(db);
        var note = new ClinicalNote
        {
            AppointmentId = apptId, PatientId = PatientSelfId, ClinicId = Clinic1, DoctorId = Doctor1,
            AuthorUserId = DoctorUserId, Body = "final", Status = ClinicalNoteStates.Finalized,
            Version = 1, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            FinalizedAtUtc = DateTime.UtcNow
        };
        db.ClinicalNotes.Add(note);
        await db.SaveChangesAsync();
        note.CareCaseId = 999; // even link-only changes are rejected, matching the DB trigger
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task PreMigrationBackup_IsWrittenBeforeApplyingPendingMigrations()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ehgezly-premig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "app.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={path}").AddInterceptors(new SqlitePragmaInterceptor()).Options;
            await using (var db = new AppDbContext(options))
            {
                await db.GetService<IMigrator>().MigrateAsync("20261223035544_Round7BCaseManagement");
                await SeedLegacyDemoRowsAsync(db);
                var applied = await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true);
                Assert.NotEmpty(applied); // the fix-round migration
            }
            var backups = Directory.GetFiles(Path.Combine(dir, "backups"), "pre-migration-*.db");
            Assert.Single(backups);
            Assert.True(new FileInfo(backups[0]).Length > 0);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    /// <summary>Review-2 N1/N2/N4/N7/N8: upgrading a dirty Round7B database (duplicate
    /// timed exceptions avail/unavail, duplicate sessions referenced by a queue and a
    /// display device, duplicate normalized identities, half-time exceptions, invalid
    /// DayOfWeek with generated sessions, bad tickets/holds) must succeed via the
    /// migrator and repair each row as documented.</summary>
    [Fact]
    public async Task DirtyUpgrade_Round7BToRound8_RepairsDuplicatesAndDirtyRows()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ehgezly-dirty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "app.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={path}").AddInterceptors(new SqlitePragmaInterceptor()).Options;
            await using (var db = new AppDbContext(options))
            {
                await db.GetService<IMigrator>().MigrateAsync("20261223035544_Round7BCaseManagement");
                await SeedLegacyDemoRowsAsync(db);
                await db.Database.ExecuteSqlRawAsync("""
                    INSERT INTO BookingStatuses (BookingStatusID, StatusName, SortOrder, IsActive)
                      VALUES (1, 'Pending', 1, 1);
                    INSERT INTO PaymentMethods (PaymentMethodID, MethodName, IsActive) VALUES (1, 'Cash', 1);
                    INSERT INTO PaymentStatuses (PaymentStatusID, StatusName, IsActive) VALUES (2, 'Paid', 1);
                    -- Duplicate normalized identity (case/format variants).
                    INSERT INTO Users (UserID, FullName, Phone, Email, PasswordHash, IsActive, EmailConfirmed, PhoneConfirmed, CreatedAt) VALUES
                      (10, 'Dup A', '01000000010', 'Dup@Example.test', 'x', 1, 0, 0, '2026-01-01'),
                      (11, 'Dup B', '+20 100 000 0010', 'dup@example.TEST', 'x', 1, 0, 0, '2026-01-01');
                    -- Timed exception clash avail vs unavail at same start (N1), half-time
                    -- rows (N8), and a full-day avail/unavail clash.
                    INSERT INTO DoctorScheduleExceptions
                      (ExceptionID, DoctorID, ClinicID, ExceptionDate, StartTime, EndTime, IsAvailable, CreatedAt) VALUES
                      (1, 1, 1, '2099-01-02', '10:00:00', '11:00:00', 1, '2026-01-01'),
                      (2, 1, 1, '2099-01-02', '10:00:00', '11:00:00', 0, '2026-01-01'),
                      (3, 1, 1, '2099-01-02', '12:00:00', NULL, 0, '2026-01-01'),
                      (4, 1, 1, '2099-01-03', NULL, '13:00:00', 0, '2026-01-01'),
                      (5, 1, 1, '2099-01-04', NULL, NULL, 1, '2026-01-01'),
                      (6, 1, 1, '2099-01-04', NULL, NULL, 0, '2026-01-01');
                    -- Duplicate sessions at session 1's slot: 51 referenced only by a
                    -- display device, 101 by a queue (51/101 collide under % 50), 52 free.
                    INSERT INTO DoctorSessions
                      (SessionID, DoctorID, ClinicID, ScheduleID, SessionDate, StartTime, EndTime, MaxPatients, IsActive, CreatedAt) VALUES
                      (51, 1, 1, NULL, '2099-01-01', '09:00:00', '21:00:00', 24, 1, '2026-01-01'),
                      (52, 1, 1, NULL, '2099-01-01', '09:00:00', '21:00:00', 24, 1, '2026-01-01'),
                      (101, 1, 1, NULL, '2099-01-01', '09:00:00', '21:00:00', 24, 1, '2026-01-01');
                    INSERT INTO QueueDisplayDevices
                      (Id, DoctorSessionId, CreatedAtUtc, PairingCodeHash, PairingExpiresAtUtc)
                      VALUES (1, 51, '2026-01-01', 'dirty-pairing-hash', '2099-01-01');
                    INSERT INTO SessionQueues (Id, DoctorSessionId, Status, NextTicketNumber, CreatedAtUtc, Version)
                      VALUES (1, 101, 'Open', 0, '2026-01-01', 1);
                    -- Invalid DayOfWeek schedule with a generated session (N8).
                    INSERT INTO DoctorSchedules
                      (ScheduleID, DoctorID, ClinicID, DayOfWeek, StartTime, EndTime, SlotDurationMinutes, MaxPatients, IsActive, CreatedAt)
                      VALUES (1, 1, 1, 9, '09:00:00', '17:00:00', 30, NULL, 1, '2026-01-01');
                    INSERT INTO DoctorSessions
                      (SessionID, DoctorID, ClinicID, ScheduleID, SessionDate, StartTime, EndTime, MaxPatients, IsActive, CreatedAt)
                      VALUES (60, 1, 1, 1, '2099-02-01', '09:00:00', '17:00:00', 24, 1, '2026-01-01');
                    -- Appointments: queue members, a Pending bad hold, a Confirmed bad hold.
                    INSERT INTO Appointments
                      (AppointmentID, DoctorID, ClinicID, PatientID, BookedByUserID, BookingStatusID,
                       AppointmentDate, AppointmentTime, DurationMinutes, ConsultationPrice, QueueNumber, SessionID, HoldExpiresAt, CreatedAt) VALUES
                      (1, 1, 1, 1, 2, 2, '2099-01-01', '10:00:00', 30, '450.0', 1, 101, NULL, '2026-01-01 00:00:00'),
                      (2, 1, 1, 1, 2, 2, '2099-01-01', '11:00:00', 30, '450.0', 2, 101, NULL, '2026-01-01 00:00:00'),
                      (3, 1, 1, 1, 2, 1, '2099-01-05', '10:00:00', 30, '450.0', NULL, 1, '2026-01-01 00:00:00', '2026-01-02 00:00:00'),
                      (4, 1, 1, 1, 2, 2, '2099-01-06', '10:00:00', 30, '450.0', NULL, 1, '2026-01-01 00:00:00', '2026-01-02 00:00:00');
                    INSERT INTO QueueEntries
                      (Id, SessionQueueId, DoctorId, AppointmentId, TicketNumber, Status, JoinedAtUtc, RecallCount, Version) VALUES
                      (1, 1, 1, 1, 50, 'Waiting', '2026-01-01', 0, 1),
                      (2, 1, 1, 2, 0, 'Waiting', '2026-01-01', 0, 1);
                    -- Documented over-refund: refund rows sum to RefundedAmount (N7 clamp).
                    INSERT INTO Payments
                      (PaymentID, AppointmentID, PaymentMethodID, PaymentStatusID, Amount, RefundedAmount, Purpose, CreatedAt)
                      VALUES (1, 1, 1, 2, '100.0', '120.0', 'FullPayment', '2026-01-01');
                    INSERT INTO PaymentRefunds (RefundID, PaymentID, Amount, CreatedByUserID, CreatedAt)
                      VALUES (1, 1, '120.0', 1, '2026-01-01');
                    """);
                db.ChangeTracker.Clear();

                var applied = await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true);
                Assert.Contains(applied, m => m.EndsWith("Round8FixAllHardening"));

                // N1/N8 exceptions: blocking row kept, half-times repaired, full-day single.
                var exceptions = await db.DoctorScheduleExceptions.AsNoTracking()
                    .OrderBy(e => e.ExceptionID).ToListAsync();
                Assert.Equal(new[] { 2, 3, 4, 6 }, exceptions.Select(e => e.ExceptionID).ToArray());
                Assert.False(exceptions[0].IsAvailable);
                Assert.Equal(new TimeOnly(12, 30), exceptions[1].EndTime);
                Assert.Null(exceptions[2].StartTime);
                Assert.Null(exceptions[2].EndTime);
                Assert.False(exceptions[3].IsAvailable);

                // N2 sessions: unreferenced copy deleted, referenced copies shifted to
                // distinct seconds and deactivated, display device reference intact.
                Assert.False(await db.DoctorSessions.AnyAsync(s => s.SessionID == 52));
                var shifted = await db.DoctorSessions.AsNoTracking()
                    .Where(s => s.SessionID == 51 || s.SessionID == 101)
                    .OrderBy(s => s.SessionID).ToListAsync();
                Assert.Equal(2, shifted.Count);
                Assert.NotEqual(shifted[0].StartTime, shifted[1].StartTime);
                Assert.All(shifted, s => Assert.False(s.IsActive));
                Assert.True(await db.QueueDisplayDevices.AnyAsync(d => d.DoctorSessionId == 51));

                // N8 schedule: invalid row gone, generated session detached not deleted.
                Assert.False(await db.DoctorSchedules.AnyAsync(s => s.ScheduleID == 1));
                Assert.Null((await db.DoctorSessions.AsNoTracking()
                    .SingleAsync(s => s.SessionID == 60)).ScheduleID);

                // N7 tickets/holds/money.
                Assert.Equal(51, (await db.QueueEntries.AsNoTracking()
                    .SingleAsync(q => q.Id == 2)).TicketNumber);
                Assert.Equal(52, (await db.SessionQueues.AsNoTracking()
                    .SingleAsync(q => q.Id == 1)).NextTicketNumber);
                var holds = await db.Appointments.AsNoTracking()
                    .Where(a => a.AppointmentID == 3 || a.AppointmentID == 4)
                    .OrderBy(a => a.AppointmentID).ToListAsync();
                Assert.Equal(new DateTime(2026, 1, 2, 0, 15, 0), holds[0].HoldExpiresAt);
                Assert.Null(holds[1].HoldExpiresAt);
                Assert.Equal(100m, (await db.Payments.AsNoTracking()
                    .SingleAsync(p => p.PaymentID == 1)).RefundedAmount);

                // N4: duplicate keeps '#dup<id>' keys and stays editable afterwards.
                var dup = await db.Users.SingleAsync(u => u.UserID == 11);
                Assert.EndsWith("#dup11", dup.NormalizedEmail);
                Assert.EndsWith("#dup11", dup.NormalizedPhone);
                dup.FullName = "Dup B edited";
                await db.SaveChangesAsync();
                Assert.EndsWith("#dup11", dup.NormalizedEmail);
                Assert.EndsWith("#dup11", dup.NormalizedPhone);
            }
            // N5: pre-migration backup carries a checksum sidecar.
            var backups = Directory.GetFiles(Path.Combine(dir, "backups"), "pre-migration-*.db");
            Assert.Single(backups);
            Assert.True(File.Exists(backups[0] + ".sha256"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task PatientOverlapTrigger_RejectsRawSqlInsertAndUpdate()
    {
        using var t = new TestDb();
        var db = t.Db;
        await BookCashAsync(db); // patient at 10:00 with doctor 1 tomorrow
        var date = CairoTime.Today.AddDays(1);
        var otherSession = await db.DoctorSessions.AsNoTracking()
            .Where(s => s.DoctorID == Doctor3 && s.ClinicID == Clinic1 && s.SessionDate == date && s.IsActive)
            .Select(s => s.SessionID).FirstAsync();
        // Same patient, different doctor, overlapping time: raw SQL insert is rejected
        // by the patient trigger (not the doctor trigger).
        var insertEx = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Appointments (DoctorID, ClinicID, PatientID, BookedByUserID, BookingStatusID, " +
            "AppointmentDate, AppointmentTime, DurationMinutes, ConsultationPrice, SessionID, CreatedAt) " +
            "VALUES ({0}, {1}, {2}, {3}, 2, {4}, '10:15:00', 30, '450.0', {5}, '2026-01-01')",
            Doctor3, Clinic1, PatientSelfId, PatientUserId, date.ToString("yyyy-MM-dd"), otherSession));
        Assert.Contains("patient_appointment_overlap", insertEx.Message);

        // A non-overlapping row can be inserted, but moving it into the overlap via
        // raw UPDATE is rejected too.
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Appointments (DoctorID, ClinicID, PatientID, BookedByUserID, BookingStatusID, " +
            "AppointmentDate, AppointmentTime, DurationMinutes, ConsultationPrice, SessionID, CreatedAt) " +
            "VALUES ({0}, {1}, {2}, {3}, 2, {4}, '12:00:00', 30, '450.0', {5}, '2026-01-01')",
            Doctor3, Clinic1, PatientSelfId, PatientUserId, date.ToString("yyyy-MM-dd"), otherSession);
        var updateEx = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
            "UPDATE Appointments SET AppointmentTime = '10:15:00' " +
            "WHERE DoctorID = {0} AND AppointmentDate = {1} AND AppointmentTime = '12:00:00'",
            Doctor3, date.ToString("yyyy-MM-dd")));
        Assert.Contains("patient_appointment_overlap", updateEx.Message);
    }

    [Fact]
    public async Task AppendOnlyTriggers_RejectRawSqlUpdateAndDelete()
    {
        using var t = new TestDb();
        var db = t.Db;
        var audit = new AuditLog
        {
            ActorRole = "Patient", Action = "test.action", EntityType = "Appointment",
            Outcome = "Success", CorrelationId = "test-correlation"
        };
        db.AuditLogs.Add(audit);
        var apptId = await BookCashAsync(db);
        var note = new ClinicalNote
        {
            AppointmentId = apptId, PatientId = PatientSelfId, ClinicId = Clinic1, DoctorId = Doctor1,
            AuthorUserId = DoctorUserId, Body = "final", Status = ClinicalNoteStates.Finalized,
            Version = 1, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            FinalizedAtUtc = DateTime.UtcNow
        };
        db.ClinicalNotes.Add(note);
        await db.SaveChangesAsync();

        // Raw SQL bypasses the EF guard; the DB triggers are the second layer.
        var auditUpdate = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("UPDATE AuditLogs SET Action = 'tampered' WHERE Id = {0}", audit.Id));
        Assert.Contains("append-only", auditUpdate.Message);
        await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("DELETE FROM AuditLogs WHERE Id = {0}", audit.Id));
        var noteUpdate = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("UPDATE ClinicalNotes SET Body = 'tampered' WHERE Id = {0}", note.Id));
        Assert.Contains("immutable", noteUpdate.Message);
        await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("DELETE FROM ClinicalNotes WHERE Id = {0}", note.Id));
    }

    [Fact]
    public async Task EnsureTriggers_RecreatesTamperedTriggerBody()
    {
        using var t = new TestDb();
        var db = t.Db;
        var audit = new AuditLog
        {
            ActorRole = "Patient", Action = "test.action", EntityType = "Appointment",
            Outcome = "Success", CorrelationId = "test-correlation"
        };
        db.AuditLogs.Add(audit);
        await db.SaveChangesAsync();
        // Same name, neutered body: IF NOT EXISTS alone would leave this in place.
        await db.Database.ExecuteSqlRawAsync(
            "DROP TRIGGER trg_AuditLogs_NoUpdate; " +
            "CREATE TRIGGER trg_AuditLogs_NoUpdate BEFORE UPDATE ON AuditLogs BEGIN SELECT 1; END;");
        await DatabaseMigrator.EnsureTriggersAsync(db);
        var ex = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("UPDATE AuditLogs SET Action = 'tampered' WHERE Id = {0}", audit.Id));
        Assert.Contains("append-only", ex.Message);
    }

    [Fact]
    public async Task HttpAuth_CookieByDefault_BearerOnRequest_CsrfAndStampRevocation()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, jobs: false);
        using var plain = new HttpClient(new HttpClientHandler { UseProxy = false })
        { BaseAddress = host.Client.BaseAddress };

        // Default login: HttpOnly cookie, no token in body.
        using var login = await plain.PostAsJsonAsync("/api/auth/login",
            new { email = "patient@ehgezly.local", password = TestKit.DemoPassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = await login.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(loginBody.TryGetProperty("token", out _));
        Assert.True(login.Headers.TryGetValues("Set-Cookie", out var cookies));
        var cookie = cookies.Single(c => c.StartsWith("ehgezly-auth="));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        var cookiePair = cookie.Split(';')[0];

        // Cookie authenticates /api/me; pagination header present on list endpoint.
        using var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        meReq.Headers.Add("Cookie", cookiePair);
        using var me = await plain.SendAsync(meReq);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);

        using var listReq = new HttpRequestMessage(HttpMethod.Get, "/api/appointments?skip=0&take=5");
        listReq.Headers.Add("Cookie", cookiePair);
        using var list = await plain.SendAsync(listReq);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.True(list.Headers.Contains("X-Total-Count"));

        // Cookie-authenticated mutation without the CSRF header is rejected.
        using var csrfReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        csrfReq.Headers.Add("Cookie", cookiePair);
        using var csrf = await plain.SendAsync(csrfReq);
        Assert.Equal(HttpStatusCode.Forbidden, csrf.StatusCode);

        // Bearer mode returns a token; bumping the security stamp revokes it.
        var token = await host.LoginAsync("patient@ehgezly.local");
        host.Authorize(token);
        using var meBearer = await host.Client.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.OK, meBearer.StatusCode);
        await host.DbAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.UserID == PatientUserId);
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            await db.SaveChangesAsync();
        });
        using var meRevoked = await host.Client.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, meRevoked.StatusCode);
    }
}
