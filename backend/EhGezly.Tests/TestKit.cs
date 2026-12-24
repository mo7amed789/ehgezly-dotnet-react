using System.Security.Claims;
using System.Text.Json;
using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using EhGezly.Api.Services;

namespace EhGezly.Tests;

/// <summary>Fresh in-memory SQLite database seeded exactly like the application does.</summary>
public sealed class TestDb : IDisposable
{
    private readonly SqliteConnection _connection;
    public AppDbContext Db { get; }

    public TestDb()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        Db = new AppDbContext(options);
        Db.Database.Migrate(); // schema comes only from EF Core migrations (Round 3 Task C)
        // EF SQLite table rebuilds drop triggers; the app re-installs them on startup.
        DatabaseMigrator.EnsureTriggersAsync(Db).GetAwaiter().GetResult();
        Seed.RunAsync(Db, includeDemoData: true, demoPassword: TestKit.DemoPassword, isDevelopment: true).GetAwaiter().GetResult();
        Db.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        Db.Dispose();
        _connection.Dispose();
    }
}

/// <summary>
/// Real file-backed SQLite database (WAL + busy_timeout + foreign_keys via the app's
/// SqlitePragmaInterceptor, and the appointment-overlap triggers from Seed). Used by the
/// concurrency/trigger tests because independent DbContexts must hit the same database file
/// over separate connections.
/// </summary>
public sealed class FileTestDb : IDisposable
{
    private readonly System.Collections.Concurrent.ConcurrentBag<AppDbContext> _contexts = new();
    public string Path { get; }
    public DbContextOptions<AppDbContext> Options { get; }

    public FileTestDb()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ehgezly-test-{Guid.NewGuid():N}.db");
        Options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={Path}")
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options;
        using var db = NewContext();
        db.Database.Migrate(); // schema comes only from EF Core migrations (Round 3 Task C)
        DatabaseMigrator.EnsureTriggersAsync(db).GetAwaiter().GetResult();
        Seed.RunAsync(db, includeDemoData: true, demoPassword: TestKit.DemoPassword, isDevelopment: true).GetAwaiter().GetResult();
    }

    public AppDbContext NewContext()
    {
        var db = new AppDbContext(Options);
        _contexts.Add(db);
        return db;
    }

    public void Dispose()
    {
        foreach (var db in _contexts) db.Dispose();
        using (var pool = new SqliteConnection($"Data Source={Path}")) SqliteConnection.ClearPool(pool);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(Path + suffix); } catch { /* best effort temp cleanup */ }
        }
    }
}

public static class TestKit
{
    /// <summary>Test-only demo seed password (production code has no demo password constant;
    /// demo users are seeded only in Development with Demo:Password configured).</summary>
    public const string DemoPassword = "TestOnly-Demo!Pass#2026";
    // Seeded user IDs (insertion order in Seed.RunAsync).
    public const int AdminUserId = 1, PatientUserId = 2, ReceptionUserId = 3, DoctorUserId = 4;
    public const int PatientSelfId = 1, PatientSonId = 2;
    public const int Doctor1 = 1, Doctor3 = 3; // both work at clinic 1
    public const int Clinic1 = 1;

    public static IConfiguration Config() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = "test-only-signing-key-for-ehg ezly-unit-tests-0123456789-abcdefghijklmnopqrstuvwxyz",
            ["Jwt:Issuer"] = "EhGezly",
            ["Jwt:Audience"] = "EhGezly",
            ["DemoMode"] = "true", // Development+DemoMode also bypasses the captcha in direct-controller tests
            ["Demo:Password"] = DemoPassword
        }).Build();

    /// <summary>RequestServices for direct-controller tests: controllers fail closed when
    /// payment options are absent (B-42), so tests supply Development-shaped options/config.</summary>
    private static readonly IServiceProvider TestServices = new ServiceCollection()
        .AddSingleton<IOptions<PaymentGatewayOptions>>(Options.Create(
            new PaymentGatewayOptions { Provider = "Simulated", OnlineEnabled = true }))
        .AddSingleton<IConfiguration>(Config())
        .AddSingleton<IHostEnvironment>(new TestHostEnvironment())
        .AddSingleton(TimeProvider.System)
        .BuildServiceProvider();

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "EhGezly.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    public static T As<T>(T controller, int userId, params string[] roles) where T : ControllerBase
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
                RequestServices = TestServices
            }
        };
        controller.HttpContext.Request.Headers["X-EhGezly-Client"] = "web";
        controller.HttpContext.Request.Headers["X-Auth-Mode"] = "bearer";
        return controller;
    }

    /// <summary>Attach a bare HttpContext (CSRF/bearer headers, loopback) to a controller
    /// constructed directly in tests.</summary>
    public static T WithHttp<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = TestServices } };
        controller.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        controller.HttpContext.Request.Headers["X-EhGezly-Client"] = "web";
        controller.HttpContext.Request.Headers["X-Auth-Mode"] = "bearer";
        return controller;
    }

    public static async Task<(int Status, JsonElement? Body)> Result(IActionResult result)
    {
        var status = result switch
        {
            ForbidResult => 403,
            UnauthorizedResult => 401,
            NotFoundResult => 404,
            BadRequestResult => 400,
            ConflictResult => 409,
            NoContentResult => 204,
            ObjectResult o => o.StatusCode ?? 200,
            StatusCodeResult s => s.StatusCode,
            _ => throw new InvalidOperationException(
                $"TestKit.Result cannot map {result.GetType().Name}; extend the mapping explicitly instead of assuming 200.")
        };
        if (result is ObjectResult obj && obj.Value is not null)
        {
            // Mirror the ASP.NET Core default: camelCase JSON.
            var raw = JsonSerializer.Serialize(obj.Value,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            return (status, JsonDocument.Parse(raw).RootElement.Clone());
        }
        return (status, null);
    }

    /// <summary>Minimal demo-shaped rows via raw SQL using only baseline columns, for
    /// migration-upgrade tests that seed on an intermediate schema where the current EF
    /// model has columns that do not exist yet.</summary>
    public static async Task SeedLegacyDemoRowsAsync(AppDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO BookingStatuses (BookingStatusID, StatusName, SortOrder, IsActive) VALUES (2, 'Confirmed', 2, 1);
            INSERT INTO Users (UserID, FullName, Phone, Email, PasswordHash, IsActive, EmailConfirmed, PhoneConfirmed, CreatedAt) VALUES
              (1, 'Admin', '01000000001', 'admin@ehgezly.local', 'x', 1, 0, 0, '2026-01-01'),
              (2, 'Patient', '01000000002', 'patient@ehgezly.local', 'x', 1, 0, 0, '2026-01-01'),
              (4, 'Doctor', '01000000004', 'doctor@ehgezly.local', 'x', 1, 0, 0, '2026-01-01');
            INSERT INTO Specializations (SpecializationID, Name, IsActive, CreatedAt) VALUES (1, 'Cardiology', 1, '2026-01-01');
            INSERT INTO Clinics (ClinicID, Name, Address, IsActive, CreatedAt) VALUES (1, 'Clinic', 'Cairo', 1, '2026-01-01');
            INSERT INTO Doctors (DoctorID, UserID, SpecializationID, IsActive, CreatedAt) VALUES (1, 4, 1, 1, '2026-01-01');
            INSERT INTO DoctorClinics (DoctorID, ClinicID, ConsultationPrice, ConsultationDurationMinutes, IsActive, CreatedAt)
              VALUES (1, 1, '450.0', 30, 1, '2026-01-01');
            INSERT INTO Patients (PatientID, OwnerUserID, FullName, RelationshipType, Phone, IsActive, CreatedAt)
              VALUES (1, 2, 'Patient', 'Self', '01000000002', 1, '2026-01-01');
            INSERT INTO DoctorSessions (SessionID, DoctorID, ClinicID, ScheduleID, SessionDate, StartTime, EndTime, MaxPatients, IsActive, CreatedAt)
              VALUES (1, 1, 1, NULL, '2099-01-01', '09:00:00', '21:00:00', 24, 1, '2026-01-01');
            """);
        db.ChangeTracker.Clear();
    }

    public static PaymentGatewayResolver TestGateways() => new(new SimulatedPaymentGateway(),
        Options.Create(new PaymentGatewayOptions { Provider = "Simulated", OnlineEnabled = true }));

    public static AppointmentsController Appointments(AppDbContext db, int userId, params string[] roles) =>
        As(new AppointmentsController(db, null,
            new PaymentService(db, TestGateways(), TimeProvider.System)), userId, roles);
    public static PublicController Public(AppDbContext db) => WithHttp(new PublicController(db));
    public static AuthController Auth(AppDbContext db) => WithHttp(new AuthController(db, Config(), new TestHostEnvironment()));
    public static AdminController Admin(AppDbContext db) => As(new AdminController(db), AdminUserId, "PlatformAdmin");
    public static AdminExtrasController AdminExtras(AppDbContext db) =>
        As(new AdminExtrasController(db), AdminUserId, "PlatformAdmin");
    public static AdminSchedulesController AdminSchedules(AppDbContext db) =>
        As(new AdminSchedulesController(db), AdminUserId, "PlatformAdmin");
    public static AdminPaymentsController AdminPayments(AppDbContext db) =>
        As(new AdminPaymentsController(db, null,
            new PaymentRefundService(db, TestGateways(), TimeProvider.System)), AdminUserId, "PlatformAdmin");
    public static SchedulesController Schedules(AppDbContext db, int userId, params string[] roles) =>
        As(new SchedulesController(db), userId, roles);
}
