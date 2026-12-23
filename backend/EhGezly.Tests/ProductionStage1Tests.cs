using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EhGezly.Api;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>Stage 1 production hardening tests on disposable SQLite databases only.</summary>
public sealed class ProductionStage1Tests
{
    private const string StrongProdJwt = "prod-signing-7Hq2!mZ9#xLp4@vRw8$nKc3^tYs6&bFd1!gJ5%hN7*qW3(eR9)zX2_cV6";

    private static string ApiContentRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../EhGezly.Api"));

    private static Dictionary<string, string?> ProductionSettings(string dbPath, string keysDir,
        string jwtKey = StrongProdJwt)
    {
        return new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = $"Data Source={dbPath}",
            ["Database:Provider"] = "Sqlite",
            ["Database:MigrateOnStartup"] = "false",
            ["DemoMode"] = "false",
            ["Jwt:Key"] = jwtKey,
            ["Jwt:Issuer"] = "EhGezly",
            ["Jwt:Audience"] = "EhGezly",
            ["Payments:Provider"] = "Simulated",
            ["Payments:OnlineEnabled"] = "false",
            ["Email:Enabled"] = "false",
            ["Email:Provider"] = "Disabled",
            ["Email:PublicBaseUrl"] = "https://app.example.test",
            ["Cors:AllowedOrigins:0"] = "https://app.example.test",
            ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1",
            ["ForwardedHeaders:ForwardLimit"] = "1",
            ["DataProtection:KeysDirectory"] = keysDir,
            ["AdminBootstrap:Enabled"] = "false",
            ["BackgroundJobs"] = "false",
            ["RateLimit:Auth:PermitLimit"] = "1000",
        };
    }

    private static Task<WebApplication> BuildProductionAppAsync(Dictionary<string, string?> settings) =>
        EhGezlyApplication.BuildAsync(
            ["--environment", "Production", "--contentRoot", ApiContentRoot(), "--urls", "http://127.0.0.1:0"],
            builder =>
            {
                builder.Configuration.AddInMemoryCollection(settings);
                builder.Logging.ClearProviders();
            });

    [Fact]
    public async Task ProductionStartup_FailsFast_OnUnsafeConfiguration()
    {
        using var file = new FileTestDb();
        var keysDir = Path.Combine(Path.GetTempPath(), $"ehgezly-dp-fail-{Guid.NewGuid():N}");
        try
        {
            async Task ExpectFailure(Dictionary<string, string?> overrides, string expectedFragment)
            {
                var settings = ProductionSettings(file.Path, keysDir);
                foreach (var (k, v) in overrides) settings[k] = v;
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => BuildProductionAppAsync(settings));
                Assert.Contains(expectedFragment, ex.Message, StringComparison.OrdinalIgnoreCase);
            }

            await ExpectFailure(new() { ["Jwt:Key"] = "" }, "Jwt:Key");
            await ExpectFailure(new() { ["Jwt:Key"] = "short" }, "Jwt:Key");
            await ExpectFailure(new()
            {
                ["Jwt:Key"] = "abcd1234abcd1234abcd1234abcd1234abcd1234abcd1234abcd1234abcd1234abcd1234"
            }, "Jwt:Key");
            await ExpectFailure(new() { ["Jwt:Key"] = "REPLACE_WITH_SECRET_MANAGER_VALUE_AT_LEAST_32_CHARACTERS" }, "Jwt:Key");
            await ExpectFailure(new() { ["Jwt:Key"] = new string('a', 48) }, "Jwt:Key");
            await ExpectFailure(new() { ["Payments:OnlineEnabled"] = "true" }, "simulated provider");
            await ExpectFailure(new() { ["DemoMode"] = "true" }, "DemoMode=true is not allowed");
            await ExpectFailure(new() { ["Email:PublicBaseUrl"] = "http://app.example.test" }, "Email:PublicBaseUrl");
            await ExpectFailure(new() { ["Email:PublicBaseUrl"] = "https://localhost" }, "Email:PublicBaseUrl");
            await ExpectFailure(new() { ["Email:Provider"] = "Capture" }, "Email:Provider=Capture");
            await ExpectFailure(new()
            {
                ["Email:Enabled"] = "true", ["Email:Provider"] = "Smtp",
                ["Email:ActivationUtc"] = "2020-01-01T00:00:00Z", ["Email:SmtpHost"] = "",
                ["Email:SmtpPort"] = "587", ["Email:UseTls"] = "true",
                ["Email:FromAddress"] = "no-reply@example.test"
            }, "Enabled SMTP delivery requires");
            await ExpectFailure(new()
            {
                ["Email:Enabled"] = "true", ["Email:Provider"] = "Smtp",
                ["Email:ActivationUtc"] = "2020-01-01T00:00:00Z", ["Email:SmtpHost"] = "smtp.example.test",
                ["Email:SmtpUsername"] = "REPLACE_ME", ["Email:SmtpPassword"] = "REPLACE_ME_LONG_PASSWORD_1234",
                ["Email:SmtpPort"] = "587", ["Email:UseTls"] = "true",
                ["Email:FromAddress"] = "no-reply@example.test"
            }, "Enabled SMTP delivery requires");
            await ExpectFailure(new()
            {
                ["Email:Enabled"] = "true", ["Email:Provider"] = "Smtp",
                ["Email:ActivationUtc"] = "2020-01-01T00:00:00Z", ["Email:SmtpHost"] = "smtp.example.test",
                ["Email:SmtpUsername"] = "smtp-user", ["Email:SmtpPassword"] = "smtp-secret-value-12345",
                ["Email:SmtpPort"] = "587", ["Email:UseTls"] = "false",
                ["Email:FromAddress"] = "no-reply@example.test"
            }, "Enabled SMTP delivery requires");

            // Pending migrations on an existing empty SQLite file must fail fast.
            var emptyDb = Path.Combine(Path.GetTempPath(), $"ehgezly-prod-pending-{Guid.NewGuid():N}.db");
            try
            {
                await File.WriteAllBytesAsync(emptyDb, Array.Empty<byte>());
                var settings = ProductionSettings(emptyDb, keysDir);
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => BuildProductionAppAsync(settings));
                Assert.Contains("pending", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                    try { File.Delete(emptyDb + suffix); } catch { /* best effort */ }
            }
        }
        finally
        {
            try { if (Directory.Exists(keysDir)) Directory.Delete(keysDir, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void PaymentOptions_AllowSimulationOnlyForCashDisabledOutsideDevelopment()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new PaymentGatewayOptions { Provider = "Simulated", OnlineEnabled = true }.Validate(development: false));
        new PaymentGatewayOptions { Provider = "Simulated", OnlineEnabled = false }.Validate(development: false);
        new PaymentGatewayOptions { Provider = "None", OnlineEnabled = false }.Validate(development: false);
        Assert.Throws<InvalidOperationException>(() =>
            new PaymentGatewayOptions { Provider = "Simulated", OnlineEnabled = true, AllowSimulatedOutsideDevelopment = true }
                .Validate(development: false));
    }

    [Fact]
    public async Task AdminBootstrap_IsIdempotent_StrongPassword_NoDemoAccount_AndAuditedWithoutSecrets()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"ehgezly-prod-empty-migrated-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath}").AddInterceptors(new SqlitePragmaInterceptor()).Options;
        try
        {
            await using var db = new AppDbContext(options);
            await DatabaseMigrator.InitializeAsync(db, migrateOnStartup: true, seedDemoData: false); // all migrations + reference rows, no demo accounts
            Assert.Empty(await db.Users.ToListAsync());
            Assert.Equal(0, await db.Appointments.CountAsync());

            var weak = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AdminBootstrap.EnsureAdminAsync(db, "admin@example.test", "OnlyLength14Characters", "Admin", "01000000000"));
            Assert.Contains("strong", weak.Message, StringComparison.OrdinalIgnoreCase);
            var weak2 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AdminBootstrap.EnsureAdminAsync(db, "admin@example.test", "short", "Admin", "01000000000"));
            Assert.Contains("strong", weak2.Message, StringComparison.OrdinalIgnoreCase);

            const string strongPassword = "Stage1-Admin!Pass#2026";
            var first = await AdminBootstrap.EnsureAdminAsync(db, "ADMIN@example.test ", strongPassword, "Pilot Admin", "01012345678");
            Assert.True(first.Created);
            Assert.True(first.UserId > 0);
            var user = await db.Users.AsNoTracking().Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
                .SingleAsync(u => u.UserID == first.UserId);
            Assert.Equal("admin@example.test", user.Email);
            Assert.False(user.Email.EndsWith("@ehgezly.local", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("PlatformAdmin", Assert.Single(user.UserRoles).Role.RoleName);
            Assert.Equal(1, await db.Users.CountAsync());
            Assert.Equal(0, await db.Patients.CountAsync());
            var storedHash = user.PasswordHash;

            var second = await AdminBootstrap.EnsureAdminAsync(db, "other-admin@example.test", "Another-Strong!Pass#2026", "Other", "01099999999");
            Assert.False(second.Created);
            Assert.Equal(1, await db.Users.CountAsync());
            Assert.Equal(storedHash, (await db.Users.AsNoTracking().SingleAsync(u => u.UserID == first.UserId)).PasswordHash);
            var audit = Assert.Single(await db.AuditLogs.AsNoTracking().Where(a => a.Action == AdminBootstrap.AuditAction).ToListAsync());
            Assert.Equal("System", audit.ActorRole);
            Assert.Equal("{}", audit.DetailsJson);
            Assert.DoesNotContain(strongPassword, audit.DetailsJson, StringComparison.Ordinal);
            Assert.DoesNotContain(storedHash, audit.DetailsJson, StringComparison.Ordinal);

            // Login through the controller with the bootstrapped admin works on the empty database.
            await using (var context = new AppDbContext(options))
            {
                var auth = TestKit.WithHttp(new EhGezly.Api.Controllers.AuthController(context,
                    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Jwt:Key"] = StrongProdJwt
                    }).Build()));
                var result = await auth.Login(new EhGezly.Api.Dtos.LoginDto { Email = "admin@example.test", Password = strongPassword });
                var (status, body) = await TestKit.Result(result);
                Assert.Equal(200, status);
                Assert.Equal("PlatformAdmin", body!.Value.GetProperty("user").GetProperty("roles")[0].GetString());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(dbPath + suffix); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task DataProtectionKeys_PersistAcrossProductionHostRestart()
    {
        using var file = new FileTestDb();
        var keysDir = Path.Combine(Path.GetTempPath(), $"ehgezly-dp-restart-{Guid.NewGuid():N}");
        try
        {
            var settings = ProductionSettings(file.Path, keysDir);
            string protectedValue;
            var app1 = await BuildProductionAppAsync(settings);
            await using (app1)
            {
                var provider = app1.Services.GetRequiredService<IDataProtectionProvider>();
                protectedValue = provider.CreateProtector("stage1-persistence").Protect("survives-restart");
            }
            Assert.NotEmpty(Directory.GetFiles(keysDir, "key-*.xml"));

            var app2 = await BuildProductionAppAsync(settings);
            await using (app2)
            {
                var provider = app2.Services.GetRequiredService<IDataProtectionProvider>();
                Assert.Equal("survives-restart", provider.CreateProtector("stage1-persistence").Unprotect(protectedValue));
            }
        }
        finally
        {
            try { if (Directory.Exists(keysDir)) Directory.Delete(keysDir, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Logs_DoNotContainTokensCodesPasswordsOrClinicalNoteContent()
    {
        using var file = new FileTestDb();
        var capture = new CapturingLoggerProvider();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false,
            configureServices: services => services.AddSingleton<ILoggerProvider>(capture));
        var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Stage1Probe");
        log.LogWarning("stage1-log-probe-visible");
        Assert.Contains(capture.Lines, line => line.Contains("stage1-log-probe-visible"));

        const string wrongPassword = "Wrong-Stage1-Password!";
        using (var bad = await host.Client.PostAsJsonAsync("/api/auth/login",
            new { email = "patient@ehgezly.local", password = wrongPassword }))
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);

        var admin = await host.LoginAsync("admin@ehgezly.local");
        var doctor = await host.LoginAsync("doctor@ehgezly.local");
        var reception = await host.LoginAsync("reception@ehgezly.local");
        var patient = await host.LoginAsync("patient@ehgezly.local");

        // A display pairing code and display credential.
        var sessionId = 0;
        await host.DbAsync(async db => sessionId = await db.DoctorSessions
            .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == CairoTime.Today)
            .OrderBy(s => s.StartTime).Select(s => s.SessionID).FirstAsync());
        using var pairingRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/queues/sessions/{sessionId}/display-pairing")
        {
            Content = JsonContent.Create(new { label = "Stage1 log test" })
        };
        pairingRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", reception);
        using var pairingResponse = await host.Client.SendAsync(pairingRequest);
        pairingResponse.EnsureSuccessStatusCode();
        var pairingJson = await pairingResponse.Content.ReadFromJsonAsync<JsonElement>();
        var code = pairingJson.GetProperty("code").GetString()!;
        using var paired = await host.Client.PostAsJsonAsync("/api/display/pair", new { code });
        paired.EnsureSuccessStatusCode();
        var displayToken = (await paired.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        // SignalR negotiate with access_token in the query string must not appear in logs.
        using (var negotiate = await host.Client.PostAsync(
            $"/hubs/queue/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(doctor)}", content: null))
            Assert.True(negotiate.IsSuccessStatusCode, $"negotiate status {(int)negotiate.StatusCode}");

        // Doctor draft note marker; audit/logs must never contain clinical text.
        var appointmentId = 0;
        await host.DbAsync(async db =>
        {
            var session = await db.DoctorSessions.Include(s => s.DoctorClinic)
                .SingleAsync(s => s.SessionID == sessionId);
            var appt = new Appointment
            {
                DoctorID = session.DoctorID, ClinicID = session.ClinicID, PatientID = PatientSelfId,
                BookedByUserID = PatientUserId, BookingStatusID = Lookup.Confirmed,
                AppointmentDate = session.SessionDate, AppointmentTime = new TimeOnly(9, 0),
                DurationMinutes = session.DoctorClinic.ConsultationDurationMinutes,
                ConsultationPrice = session.DoctorClinic.ConsultationPrice, QueueNumber = 901, SessionID = sessionId
            };
            db.Appointments.Add(appt);
            await db.SaveChangesAsync();
            appointmentId = appt.AppointmentID;
        });
        const string noteMarker = "STAGE1-LOG-NOTE-MARKER ملاحظة سريرية";
        using (var draft = new HttpRequestMessage(HttpMethod.Put, $"/api/doctor-workspace/appointments/{appointmentId}/note")
        {
            Content = JsonContent.Create(new { body = noteMarker, version = 0 })
        })
        {
            draft.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", doctor);
            using var draftResponse = await host.Client.SendAsync(draft);
            draftResponse.EnsureSuccessStatusCode();
        }

        var allLogs = string.Join("\n", capture.Lines);
        foreach (var secret in new[] { wrongPassword, TestKit.DemoPassword, admin, doctor, reception, patient,
                     code, displayToken, noteMarker })
            Assert.DoesNotContain(secret, allLogs, StringComparison.Ordinal);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Lines, categoryName);
        public void Dispose() { }
        private sealed class CaptureLogger(ConcurrentQueue<string> lines, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)}");
        }
    }
}

