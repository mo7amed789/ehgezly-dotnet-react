using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EhGezly.Api.Controllers;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>
/// Manual password-reset links + email removal.
/// There is no SMTP/outbox: admins (any non-admin) and reception (patients of
/// their clinics) generate secret one-time links and hand them over.
/// </summary>
public class ManualPasswordResetTests
{
    private static string TokenOf(JsonElement body) =>
        body.GetProperty("resetPath").GetString()!["/#resetPassword=".Length..];

    private static async Task<string> AdminLinkAsync(EhGezly.Api.Data.AppDbContext db, int userId)
    {
        var (status, body) = await Result(await AdminExtras(db).CreatePasswordResetLink(userId));
        Assert.Equal(200, status);
        Assert.StartsWith("/#resetPassword=", body!.Value.GetProperty("resetPath").GetString());
        var expires = body.Value.GetProperty("expiresAtUtc").GetDateTime();
        Assert.InRange(expires, DateTime.UtcNow.AddHours(1.9), DateTime.UtcNow.AddHours(2.1));
        return TokenOf(body.Value);
    }

    [Fact]
    public async Task AdminLink_NewLinkRevokesPrevious_AndConsumesOnce()
    {
        using var t = new TestDb(); var db = t.Db;
        var first = await AdminLinkAsync(db, PatientUserId);
        var second = await AdminLinkAsync(db, PatientUserId);
        Assert.NotEqual(first, second);
        // Previous link is revoked.
        Assert.Equal(400, (await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        { Token = first, NewPassword = "FreshPass@123" }))).Status);
        // Weak / unchanged passwords do not burn the live link.
        Assert.Equal(400, (await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        { Token = second, NewPassword = "short" }))).Status);
        var unchanged = await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        { Token = second, NewPassword = DemoPassword }));
        Assert.Equal(400, unchanged.Status);
        Assert.Equal("password_unchanged", unchanged.Body!.Value.GetProperty("code").GetString());
        var stampBefore = await db.Users.Where(u => u.UserID == PatientUserId)
            .Select(u => u.SecurityStamp).FirstAsync();
        Assert.Equal(200, (await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        { Token = second, NewPassword = "FreshPass@123" }))).Status);
        // Sessions invalidated via stamp rotation; replay rejected.
        db.ChangeTracker.Clear();
        Assert.NotEqual(stampBefore, await db.Users.Where(u => u.UserID == PatientUserId)
            .Select(u => u.SecurityStamp).FirstAsync());
        Assert.Equal(400, (await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        { Token = second, NewPassword = "AnotherPass@123" }))).Status);
        // Audit: creation + reset recorded, raw token nowhere in audit details.
        Assert.Equal(2, await db.AuditLogs.CountAsync(a => a.Action == AuditActions.PasswordResetLinkCreated));
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.Action == AuditActions.PasswordReset &&
            a.Outcome == AuditOutcomes.Success));
        Assert.DoesNotContain(second, string.Join("", await db.AuditLogs
            .Select(a => a.DetailsJson).ToListAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdminLink_ExpiredLinkRejected()
    {
        using var t = new TestDb(); var db = t.Db;
        var token = await AdminLinkAsync(db, DoctorUserId);
        var link = await db.PasswordResetLinks.SingleAsync();
        link.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        var (status, body) = await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        { Token = token, NewPassword = "FreshPass@123" }));
        Assert.Equal(400, status);
        Assert.Equal("invalid_or_expired_token", body!.Value.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AdminLink_SelfOtherAdminInactiveAndUnknownRejected()
    {
        using var t = new TestDb(); var db = t.Db;
        Assert.Equal(400, (await Result(await AdminExtras(db)
            .CreatePasswordResetLink(AdminUserId))).Status); // self
        var otherAdmin = new User
        {
            FullName = "Second Admin", Email = "admin2@example.test", Phone = "01077776665",
            NormalizedEmail = "admin2@example.test", NormalizedPhone = "01077776665",
            PasswordHash = "x", SecurityStamp = Guid.NewGuid().ToString("N")
        };
        otherAdmin.UserRoles.Add(new UserRole { RoleID = Lookup.RoleAdmin });
        db.Users.Add(otherAdmin);
        await db.SaveChangesAsync();
        Assert.Equal(403, (await Result(await AdminExtras(db)
            .CreatePasswordResetLink(otherAdmin.UserID))).Status);
        Assert.Equal(404, (await Result(await AdminExtras(db)
            .CreatePasswordResetLink(99999))).Status);
        var patient = await db.Users.FirstAsync(u => u.UserID == PatientUserId);
        patient.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Equal(409, (await Result(await AdminExtras(db)
            .CreatePasswordResetLink(PatientUserId))).Status);
        Assert.Empty(await db.PasswordResetLinks.ToListAsync());
    }

    private static async Task AddAppointmentAsync(EhGezly.Api.Data.AppDbContext db, int patientId, int dayOffset = 30)
    {
        var session = await db.DoctorSessions.FirstAsync(s => s.ClinicID == Clinic1);
        db.Appointments.Add(new Appointment
        {
            DoctorID = session.DoctorID, ClinicID = session.ClinicID, PatientID = patientId,
            BookedByUserID = PatientUserId, BookingStatusID = Lookup.Confirmed,
            AppointmentDate = CairoTime.Today.AddDays(dayOffset), AppointmentTime = new TimeOnly(7, 13),
            DurationMinutes = 30, ConsultationPrice = 100, SessionID = session.SessionID
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ReceptionLink_PatientOfTheirClinicOnly()
    {
        using var t = new TestDb(); var db = t.Db;
        var reception = As(new ReceptionPasswordResetController(db), ReceptionUserId, "Receptionist");
        // No appointment at the receptionist's clinic yet -> 404.
        Assert.Equal(404, (await Result(await reception
            .CreatePasswordResetLink(PatientSelfId))).Status);
        await AddAppointmentAsync(db, PatientSelfId);
        var (status, body) = await Result(await reception.CreatePasswordResetLink(PatientSelfId));
        Assert.Equal(200, status);
        var token = TokenOf(body!.Value);
        Assert.Equal(200, (await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        { Token = token, NewPassword = "FreshPass@123" }))).Status);
        Assert.Equal(1, await db.AuditLogs.CountAsync(a =>
            a.Action == AuditActions.PasswordResetLinkCreated &&
            a.DetailsJson!.Contains("reception_link")));
        // Walk-in patient (no account) and unknown patient -> 404.
        var walkIn = new Patient { FullName = "Walk In", Phone = "01055554443", RelationshipType = "Other" };
        db.Patients.Add(walkIn);
        await db.SaveChangesAsync();
        Assert.Equal(404, (await Result(await reception
            .CreatePasswordResetLink(walkIn.PatientID))).Status);
        Assert.Equal(404, (await Result(await reception.CreatePasswordResetLink(99999))).Status);
        // A patient row owned by a staff account is never resettable by reception.
        var staffPatient = new Patient
        {
            OwnerUserID = DoctorUserId, FullName = "Staff", RelationshipType = "Self", Phone = "01055554444"
        };
        db.Patients.Add(staffPatient);
        await db.SaveChangesAsync();
        await AddAppointmentAsync(db, staffPatient.PatientID, dayOffset: 31);
        Assert.Equal(404, (await Result(await reception
            .CreatePasswordResetLink(staffPatient.PatientID))).Status);
    }

    [Fact]
    public async Task LoginAndRegister_WorkWithoutCaptcha()
    {
        using var t = new TestDb(); var db = t.Db;
        AuthController Controller() => WithHttp(new AuthController(db, Config()));
        Assert.Equal(200, (await Result(await Controller().Register(new RegisterDto
        {
            FullName = "New Patient", Email = "new@example.test", Phone = "01066665554",
            Password = "FreshPass@123"
        }))).Status);
        Assert.Equal(200, (await Result(await Controller().Login(new LoginDto
        {
            Email = "new@example.test", Password = "FreshPass@123"
        }))).Status);
    }

    [Fact]
    public async Task Http_EmailEndpointsGone_LoginAndRoleGatesEnforced()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, jobs: false);
        // Removed email endpoints.
        foreach (var path in new[]
                 {
                     "/api/auth/verify-email", "/api/auth/resend-verification",
                     "/api/auth/forgot-password"
                 })
        {
            using var gone = await host.Client.PostAsJsonAsync(path, new { token = "x", email = "a@b.test" });
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        }
        using (var gone = await host.Client.GetAsync("/api/admin/notification-delivery"))
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);

        // Public reset request is generic for known and unknown accounts.
        using var unknown = await host.Client.PostAsJsonAsync("/api/auth/password-reset/request",
            new { email = "nobody@example.test" });
        using var known = await host.Client.PostAsJsonAsync("/api/auth/password-reset/request",
            new { email = "patient@ehgezly.local" });
        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(),
            await known.Content.ReadAsStringAsync());

        // No captcha endpoint remains, and login works without one.
        using (var gone = await host.Client.GetAsync("/api/auth/captcha"))
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        using var login = await host.Client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "patient@ehgezly.local", password = DemoPassword
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var patientToken = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;

        // A patient cannot generate reset links through admin or reception routes.
        host.Authorize(patientToken);
        using (var forbidden = await host.Client.PostAsJsonAsync(
                   $"/api/admin/users/{DoctorUserId}/password-reset-link", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using (var forbidden = await host.Client.PostAsJsonAsync(
                   $"/api/reception/patients/{PatientSelfId}/password-reset-link", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }
}
