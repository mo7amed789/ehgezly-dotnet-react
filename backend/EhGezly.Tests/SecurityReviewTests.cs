using EhGezly.Api.Controllers;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// Security review 2026-12-24 regression tests.
public class SecurityReviewTests
{
    [Fact]
    public async Task DemoDomainLogin_RejectedWhenDemoModeOff()
    {
        using var t = new TestDb(); var db = t.Db;
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["DemoMode"] = "false" }).Build();
        var auth = WithHttp(new AuthController(db, config));
        var (status, _) = await Result(await auth.Login(
            new LoginDto { Email = "admin@ehgezly.local", Password = DemoPassword }));
        Assert.Equal(401, status);
    }

    [Fact]
    public async Task Logout_RotatesSecurityStamp()
    {
        using var t = new TestDb(); var db = t.Db;
        var before = await db.Users.Where(u => u.UserID == PatientUserId)
            .Select(u => u.SecurityStamp).FirstAsync();
        var auth = As(new AuthController(db, Config()), PatientUserId, "Patient");
        var (status, _) = await Result(await auth.Logout());
        Assert.Equal(200, status);
        db.ChangeTracker.Clear();
        var after = await db.Users.Where(u => u.UserID == PatientUserId)
            .Select(u => u.SecurityStamp).FirstAsync();
        Assert.NotEqual(before, after);
    }

    [Fact]
    public async Task ChangePassword_SamePasswordRejected()
    {
        using var t = new TestDb(); var db = t.Db;
        var auth = As(new AuthController(db, Config()), PatientUserId, "Patient");
        var (status, body) = await Result(await auth.ChangePassword(new ChangePasswordDto
        { CurrentPassword = DemoPassword, NewPassword = DemoPassword }));
        Assert.Equal(400, status);
        Assert.Equal("password_unchanged", body!.Value.GetProperty("code").GetString());
    }

    [Fact]
    public async Task NewInvite_RevokesOlderInviteForSameEmail()
    {
        using var t = new TestDb(); var db = t.Db;
        await AdminExtras(db).CreateDoctorInvite(new CreateDoctorInviteDto
            { Email = "doc@example.com", ExpiresInDays = 3 });
        await AdminExtras(db).CreateDoctorInvite(new CreateDoctorInviteDto
            { Email = "doc@example.com", ExpiresInDays = 3 });
        db.ChangeTracker.Clear();
        var invites = await db.DoctorInvites.OrderBy(i => i.DoctorInviteID).ToListAsync();
        Assert.Equal(2, invites.Count);
        Assert.NotNull(invites[0].RevokedAtUtc);
        Assert.Null(invites[1].RevokedAtUtc);
    }

    [Fact]
    public async Task BookingGate_CapsActiveSelfBookings()
    {
        using var t = new TestDb(); var db = t.Db;
        var date = CairoTime.Today.AddDays(2);
        var sid = await db.DoctorSessions
            .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date)
            .Select(s => s.SessionID).FirstAsync();
        db.Appointments.Add(new Appointment
        {
            DoctorID = Doctor1, ClinicID = Clinic1, PatientID = PatientSelfId,
            BookedByUserID = PatientUserId, BookingStatusID = Lookup.Confirmed,
            AppointmentDate = date, AppointmentTime = new TimeOnly(17, 0),
            DurationMinutes = 30, ConsultationPrice = 450, SessionID = sid
        });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var options = new NoShowProtectionOptions { MaxActiveSelfBookings = 1 };
        var ex = await Assert.ThrowsAsync<ApiException>(() =>
            NoShowProtection.EnforceBookingGateAsync(db, options, PatientUserId, DateTime.UtcNow));
        Assert.Equal("too_many_active_bookings", ex.Code);
    }

    [Fact]
    public void BootstrapPassword_UsesDenylist()
    {
        Assert.NotNull(AdminBootstrap.ValidatePassword("Password123!abcd"));
    }

    [Fact]
    public async Task Book_DoctorOrAdminRole_403WithSpecificCode()
    {
        // Regression 2026-12-24: a doctor/admin account reached the patient
        // booking form and got a bare 403 at confirm. The gate must return
        // a specific code the UI can explain, and create nothing.
        using var t = new TestDb(); var db = t.Db;
        foreach (var (uid, role) in new[] { (DoctorUserId, "Doctor"), (AdminUserId, "PlatformAdmin") })
        {
            var (status, body) = await Result(await Appointments(db, uid, role).Book(new BookDto
            {
                SessionID = 1, StartMinutes = 1140, PatientID = 1, PaymentMethod = "Cash"
            }));
            Assert.Equal(403, status);
            Assert.Equal("booking_role_not_allowed", body!.Value.GetProperty("code").GetString());
        }
        Assert.Equal(0, await db.Appointments.CountAsync());
    }

    [Fact]
    public async Task Csp_MapsAllowanceOnlyWhenOptedIn_AndGeolocationSelf()
    {
        // Default: no Google Maps host anywhere in CSP; geolocation is
        // same-origin only (clinic map "my location"), camera/mic stay off.
        using var file = new FileTestDb();
        await using (var host = await NotificationTestHost.StartAsync(file, jobs: false))
        {
            var resp = await host.Client.GetAsync("/api/health/live");
            var csp = resp.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("script-src 'self';", csp);
            Assert.Contains("connect-src 'self';", csp);
            Assert.DoesNotContain("maps.googleapis.com", csp);
            var permissions = resp.Headers.GetValues("Permissions-Policy").Single();
            Assert.Equal("camera=(), microphone=(), geolocation=(self)", permissions);
        }
        // Opt-in (set together with the frontend VITE_GOOGLE_MAPS_API_KEY):
        // maps.googleapis.com appears in script-src/connect-src only; every
        // other directive is unchanged.
        using var file2 = new FileTestDb();
        await using var mapsHost = await NotificationTestHost.StartAsync(file2, jobs: false,
            extra: new Dictionary<string, string?> { ["Maps:GoogleMapsJsEnabled"] = "true" });
        var mapsResp = await mapsHost.Client.GetAsync("/api/health/live");
        var mapsCsp = mapsResp.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("script-src 'self' https://maps.googleapis.com;", mapsCsp);
        Assert.Contains("connect-src 'self' https://maps.googleapis.com;", mapsCsp);
        Assert.Contains("object-src 'none'", mapsCsp);
        Assert.Contains("frame-ancestors 'none'", mapsCsp);
        Assert.DoesNotContain("'unsafe-eval'", mapsCsp);
        Assert.DoesNotContain("script-src 'self' https://maps.googleapis.com 'unsafe-inline'", mapsCsp);
    }
}
