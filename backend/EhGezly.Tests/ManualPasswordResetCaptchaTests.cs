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
/// Manual password-reset links + arithmetic captcha + email removal.
/// There is no SMTP/outbox: admins (any non-admin) and reception (patients of
/// their clinics) generate secret one-time links and hand them over.
/// </summary>
public class ManualPasswordResetCaptchaTests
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
    public void Captcha_CorrectWrongReuseAndExpiry()
    {
        var clock = new TestUtcClock(DateTimeOffset.UtcNow);
        var captcha = new CaptchaService(clock);
        var (id, question) = captcha.Issue();
        var answer = Solve(question);
        Assert.False(captcha.Verify(id, (answer + 1).ToString())); // wrong burns it
        Assert.False(captcha.Verify(id, answer.ToString()));       // reuse rejected
        var (id2, question2) = captcha.Issue();
        Assert.True(captcha.Verify(id2, Solve(question2).ToString()));
        var (id3, question3) = captcha.Issue();
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.False(captcha.Verify(id3, Solve(question3).ToString())); // expired
        Assert.False(captcha.Verify(null, "1"));
        Assert.False(captcha.Verify("nope", "1"));
    }

    private static long Solve(string question)
    {
        // "ما ناتج 7 + 5؟" / "ما ناتج 9 - 4؟" / "ما ناتج 3 × 6؟"
        var parts = question.Replace("ما ناتج", "").Replace("؟", "").Trim()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var a = long.Parse(parts[0]); var b = long.Parse(parts[2]);
        return parts[1] switch { "+" => a + b, "-" => a - b, "×" => a * b, _ => throw new InvalidOperationException(question) };
    }

    private static IConfiguration CaptchaConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = Config()["Jwt:Key"], ["Jwt:Issuer"] = "EhGezly",
            ["Jwt:Audience"] = "EhGezly", ["DemoMode"] = "false", ["Captcha:Enabled"] = "true"
        }).Build();

    [Fact]
    public async Task Captcha_EnforcedOnLoginAndRegister()
    {
        using var t = new TestDb(); var db = t.Db;
        var captcha = new CaptchaService();
        AuthController Controller() => WithHttp(new AuthController(db, CaptchaConfig(), captcha: captcha));

        // No captcha -> 400 captcha_invalid (before any credential check).
        var missing = await Result(await Controller().Login(new LoginDto
        { Email = "patient@ehgezly.local", Password = DemoPassword }));
        Assert.Equal(400, missing.Status);
        Assert.Equal("captcha_invalid", missing.Body!.Value.GetProperty("code").GetString());
        Assert.Equal(400, (await Result(await Controller().Register(new RegisterDto
        {
            FullName = "New Patient", Email = "new@example.test", Phone = "01066665554",
            Password = "FreshPass@123"
        }))).Status);

        // Wrong answer -> 400, and the challenge cannot be reused.
        var (id, question) = captcha.Issue();
        Assert.Equal(400, (await Result(await Controller().Login(new LoginDto
        {
            Email = "patient@ehgezly.local", Password = DemoPassword,
            CaptchaId = id, CaptchaAnswer = (Solve(question) + 1).ToString()
        }))).Status);
        Assert.Equal(400, (await Result(await Controller().Login(new LoginDto
        {
            Email = "patient@ehgezly.local", Password = DemoPassword,
            CaptchaId = id, CaptchaAnswer = Solve(question).ToString()
        }))).Status);

        // Correct answer -> register proceeds (demo-domain accounts cannot
        // log in with DemoMode off, so log in as the freshly registered user).
        var (id3, question3) = captcha.Issue();
        Assert.Equal(200, (await Result(await Controller().Register(new RegisterDto
        {
            FullName = "New Patient", Email = "new@example.test", Phone = "01066665554",
            Password = "FreshPass@123", CaptchaId = id3, CaptchaAnswer = Solve(question3).ToString()
        }))).Status);
        var (id2, question2) = captcha.Issue();
        Assert.Equal(200, (await Result(await Controller().Login(new LoginDto
        {
            Email = "new@example.test", Password = "FreshPass@123",
            CaptchaId = id2, CaptchaAnswer = Solve(question2).ToString()
        }))).Status);
    }

    [Fact]
    public async Task Http_EmailEndpointsGone_CaptchaAndRoleGatesEnforced()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, jobs: false,
            extra: new Dictionary<string, string?> { ["Captcha:Enabled"] = "true" });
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

        // Login without captcha is rejected; with a solved captcha it works.
        using (var noCaptcha = await host.Client.PostAsJsonAsync("/api/auth/login",
                   new { email = "patient@ehgezly.local", password = DemoPassword }))
            Assert.Equal(HttpStatusCode.BadRequest, noCaptcha.StatusCode);
        var challenge = await host.Client.GetFromJsonAsync<JsonElement>("/api/auth/captcha");
        var captchaId = challenge.GetProperty("id").GetString();
        var answer = Solve(challenge.GetProperty("question").GetString()!);
        using var login = await host.Client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "patient@ehgezly.local", password = DemoPassword,
            captchaId, captchaAnswer = answer.ToString()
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
