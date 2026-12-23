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
