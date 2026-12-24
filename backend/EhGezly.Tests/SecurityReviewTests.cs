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
            new Dictionary<string, string?> { ["DemoMode"] = "false", ["Captcha:Enabled"] = "false" }).Build();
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
}
