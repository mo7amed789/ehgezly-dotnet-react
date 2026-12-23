using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EhGezly.Api.Data;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EhGezly.Tests;

/// <summary>Actual Kestrel application, real migrations, private capture, disposable SQLite only.</summary>
internal sealed class NotificationTestHost : IAsyncDisposable
{
    private readonly WebApplication _application;
    public HttpClient Client { get; }
    public IServiceProvider Services => _application.Services;

    private NotificationTestHost(WebApplication application, HttpClient client)
    {
        _application = application;
        Client = client;
    }

    public static async Task<NotificationTestHost> StartAsync(FileTestDb file, IEmailSender? sender = null,
        TimeProvider? clock = null, bool enabled = true, bool jobs = true,
        IDictionary<string, string?>? extra = null, Action<IServiceCollection>? configureServices = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = $"Data Source={file.Path}",
            ["Database:MigrateOnStartup"] = "true", ["Database:Provider"] = "Sqlite",
            ["DemoMode"] = "false", ["Demo:Password"] = TestKit.DemoPassword, ["BackgroundJobs"] = jobs.ToString(),
            ["Email:Enabled"] = enabled.ToString(), ["Email:Provider"] = enabled ? "Capture" : "Disabled",
            ["Email:PublicBaseUrl"] = "https://app.example.test", ["Email:PollIntervalSeconds"] = "1",
            ["Email:TimeoutSeconds"] = "30", ["Email:LeaseSeconds"] = "10",
            ["Jwt:Key"] = TestKit.Config()["Jwt:Key"],
            ["RateLimit:Auth:PermitLimit"] = "1000"
        };
        if (extra is not null) foreach (var (key, value) in extra) settings[key] = value;
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../EhGezly.Api"));
        var application = await EhGezlyApplication.BuildAsync(
            ["--environment", "Development", "--contentRoot", root, "--urls", "http://127.0.0.1:0"],
            builder =>
            {
                builder.Configuration.AddInMemoryCollection(settings);
                builder.Logging.ClearProviders(); // No request URLs, tokens, bodies or mailbox snapshots in test output.
            }, services =>
            {
                // Unrelated maintenance jobs are covered by their own tests; retain the real delivery registration.
                foreach (var descriptor in services.Where(x => x.ServiceType == typeof(IHostedService) &&
                    x.ImplementationType is { } type &&
                    (type == typeof(HoldExpiryService) || type == typeof(SessionSyncHostedService) ||
                     type == typeof(AppointmentReminderService))).ToList()) services.Remove(descriptor);
                if (clock is not null) services.AddSingleton(clock);
                if (sender is not null) services.AddSingleton(sender);
                configureServices?.Invoke(services);
            });
        await application.StartAsync();
        var address = application.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(address)
        };
        // Bearer mode for token extraction in tests + CSRF header for cookie-auth mutations.
        client.DefaultRequestHeaders.Add("X-Auth-Mode", "bearer");
        client.DefaultRequestHeaders.Add("X-EhGezly-Client", "web");
        return new NotificationTestHost(application, client);
    }

    public async Task DbAsync(Func<AppDbContext, Task> action)
    {
        await using var scope = Services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public async Task<string> LoginAsync(string email, string password = TestKit.DemoPassword)
    {
        using var response = await Client.PostAsJsonAsync("/api/auth/login", new { email, password });
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Synthetic login failed: {(int)response.StatusCode}");
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        return data.GetProperty("token").GetString()!;
    }

    public void Authorize(string token) => Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _application.StopAsync(timeout.Token);
        await _application.DisposeAsync();
    }

    public static async Task UntilAsync(Func<Task<bool>> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await predicate()) await Task.Delay(20, timeout.Token);
    }
}

internal sealed class TestUtcClock(DateTimeOffset initial) : TimeProvider
{
    private long _ticks = initial.UtcTicks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);
}

internal sealed class GateCaptureSender : IEmailSender
{
    public CaptureEmailStore Store { get; } = new();
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        Store.Add(message);
        return new EmailSendResult(true);
    }
}
