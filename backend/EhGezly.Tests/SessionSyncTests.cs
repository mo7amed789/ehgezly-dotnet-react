using EhGezly.Api.Data;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>Round 2C: daily rolling session sync, LastSyncUtc, and hosted-service safety.</summary>
public class SessionSyncTests
{
    [Fact]
    public void ScheduleDefaults_AreFiveMinutesAndTwentyFourHours()
    {
        var defaults = new ConfigurationBuilder().Build();
        Assert.Equal(TimeSpan.FromMinutes(5), SessionSyncHostedService.GetInitialDelay(defaults));
        Assert.Equal(TimeSpan.FromHours(24), SessionSyncHostedService.GetInterval(defaults));

        var overridden = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SessionSync:InitialDelaySeconds"] = "2",
            ["SessionSync:IntervalHours"] = "1"
        }).Build();
        Assert.Equal(TimeSpan.FromSeconds(2), SessionSyncHostedService.GetInitialDelay(overridden));
        Assert.Equal(TimeSpan.FromHours(1), SessionSyncHostedService.GetInterval(overridden));
    }

    [Fact]
    public async Task SyncSessions_RecordsUtcTimestamp_AndConcurrentReadsAreSafe()
    {
        using var t = new TestDb();
        var before = DateTime.UtcNow.AddSeconds(-2);

        await SchedulingService.SyncSessionsAsync(t.Db);

        var first = SchedulingService.LastSyncUtc;
        Assert.NotNull(first);
        Assert.Equal(DateTimeKind.Utc, first!.Value.Kind);
        Assert.True(first.Value >= before);
        Assert.True(first.Value <= DateTime.UtcNow.AddSeconds(5));

        // Concurrent readers always see a complete, non-decreasing timestamp.
        var reads = await Task.WhenAll(Enumerable.Range(0, 128)
            .Select(_ => Task.Run(() => SchedulingService.LastSyncUtc)));
        Assert.All(reads, r => Assert.NotNull(r));
        Assert.All(reads, r => Assert.True(r!.Value >= first.Value));

        // A later successful sync advances the timestamp.
        await Task.Delay(15);
        await SchedulingService.SyncSessionsAsync(t.Db);
        Assert.True(SchedulingService.LastSyncUtc > first);
    }

    [Fact]
    public async Task RunOnceAsync_Success_ReturnsTrue_AndUpdatesLastSyncUtc()
    {
        using var t = new FileTestDb();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o =>
            o.UseSqlite($"Data Source={t.Path}").AddInterceptors(new SqlitePragmaInterceptor()));
        using var provider = services.BuildServiceProvider();

        var service = new SessionSyncHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<SessionSyncHostedService>.Instance);

        var before = SchedulingService.LastSyncUtc;
        Assert.True(await service.RunOnceAsync());

        var after = SchedulingService.LastSyncUtc;
        Assert.NotNull(after);
        Assert.Equal(DateTimeKind.Utc, after!.Value.Kind);
        Assert.True(before is null || after > before);
    }

    [Fact]
    public async Task RunOnceAsync_Failure_ReturnsFalse_AndDoesNotRecordSuccess()
    {
        // An empty in-memory database has no tables, so the sync must fail (and be swallowed).
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite("Data Source=:memory:"));
        using var provider = services.BuildServiceProvider();

        var service = new SessionSyncHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<SessionSyncHostedService>.Instance);

        var before = SchedulingService.LastSyncUtc;
        Assert.False(await service.RunOnceAsync());
        Assert.Equal(before, SchedulingService.LastSyncUtc);
    }

    [Fact]
    public async Task HostedService_BackgroundJobsFalse_DoesNoWork()
    {
        var factory = new CountingScopeFactory();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BackgroundJobs"] = "false",
            ["SessionSync:InitialDelaySeconds"] = "0" // would run immediately if the switch were ignored
        }).Build();

        var service = new SessionSyncHostedService(
            factory, config, NullLogger<SessionSyncHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, factory.Created);
    }

    private sealed class CountingScopeFactory : IServiceScopeFactory
    {
        public int Created;

        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref Created);
            throw new InvalidOperationException("BackgroundJobs=false must not create scopes");
        }
    }
}
