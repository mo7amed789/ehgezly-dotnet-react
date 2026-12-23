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
        Seed.RunAsync(Db).GetAwaiter().GetResult();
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
        Seed.RunAsync(db).GetAwaiter().GetResult();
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
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(Path + suffix); } catch { /* best effort temp cleanup */ }
        }
    }
}

public static class TestKit
{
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
            ["DemoMode"] = "true"
        }).Build();

    public static T As<T>(T controller, int userId, params string[] roles) where T : ControllerBase
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
            }
        };
        return controller;
    }

    public static async Task<(int Status, JsonElement? Body)> Result(IActionResult result)
    {
        var status = result switch
        {
            ObjectResult o => o.StatusCode ?? 200,
            StatusCodeResult s => s.StatusCode,
            ForbidResult => 403,
            _ => 200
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

    public static AppointmentsController Appointments(AppDbContext db, int userId, params string[] roles) =>
        As(new AppointmentsController(db), userId, roles);
    public static PublicController Public(AppDbContext db) => new(db);
    public static AuthController Auth(AppDbContext db) => new(db, Config());
    public static AdminController Admin(AppDbContext db) => As(new AdminController(db), AdminUserId, "PlatformAdmin");
    public static AdminExtrasController AdminExtras(AppDbContext db) =>
        As(new AdminExtrasController(db), AdminUserId, "PlatformAdmin");
    public static AdminSchedulesController AdminSchedules(AppDbContext db) =>
        As(new AdminSchedulesController(db), AdminUserId, "PlatformAdmin");
    public static AdminPaymentsController AdminPayments(AppDbContext db) =>
        As(new AdminPaymentsController(db), AdminUserId, "PlatformAdmin");
    public static SchedulesController Schedules(AppDbContext db, int userId, params string[] roles) =>
        As(new SchedulesController(db), userId, roles);
}
