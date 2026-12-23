using EhGezly.Api.Data;

namespace EhGezly.Api.Services;

/// <summary>
/// Daily rolling sync: keeps the generated DoctorSessions window (today..today+30) advancing
/// even when nobody edits schedules. The in-process stand-in for a scheduled Hangfire job:
/// runs ~5 minutes after startup (so it never collides with the startup seed/sync), then
/// every 24 hours. Disabled with BackgroundJobs=false (same switch as HoldExpiryService).
/// A tick that changes sessions writes a System-actor summary audit row atomically; quiet ticks
/// write nothing (no polling spam). Failures are logged and audited with a sanitized error class.
/// </summary>
public class SessionSyncHostedService(
    IServiceScopeFactory scopes,
    IConfiguration config,
    ILogger<SessionSyncHostedService> logger) : BackgroundService
{
    public static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(24);

    private DateTime _lastFailureAuditUtc = DateTime.MinValue;
    private string? _lastFailureCode;

    /// <summary>Delay before the first scheduled sync (default 5 minutes; SessionSync:InitialDelaySeconds).</summary>
    public static TimeSpan GetInitialDelay(IConfiguration config) =>
        TimeSpan.FromSeconds(Math.Clamp(
            config.GetValue("SessionSync:InitialDelaySeconds", (int)DefaultInitialDelay.TotalSeconds), 0, 3600));

    /// <summary>Delay between scheduled syncs (default 24 hours; SessionSync:IntervalHours).</summary>
    public static TimeSpan GetInterval(IConfiguration config) =>
        // Minimum 1 hour: zero/negative config can never tight-loop or crash the host.
        TimeSpan.FromHours(Math.Clamp(
            config.GetValue("SessionSync:IntervalHours", (int)DefaultInterval.TotalHours), 1, 168));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("BackgroundJobs", true)) return;

        var initialDelay = GetInitialDelay(config);

        try
        {
            if (initialDelay > TimeSpan.Zero) await Task.Delay(initialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var ok = await RunOnceAsync(stoppingToken);
            failures = ok ? 0 : failures + 1;
            // Failure backoff (5m doubling, cap 1h) instead of waiting a full interval;
            // config re-read each iteration so fixes apply without restart.
            var delay = ok ? GetInterval(config)
                : TimeSpan.FromMinutes(Math.Min(60, 5 * Math.Pow(2, Math.Min(failures - 1, 4))));
            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Runs one sync tick. Returns true only when SyncSessionsAsync succeeded (which is also
    /// what updates SchedulingService.LastSyncUtc); failures are logged and never crash the host.
    /// </summary>
    public async Task<bool> RunOnceAsync(CancellationToken stoppingToken = default)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var audit = new AuditService(db, user: null, logger: logger);
            var result = await SchedulingService.SyncSessionsAsync(db, audit: audit, trigger: "scheduled");
            _lastFailureCode = null;
            logger.LogInformation(
                "SessionSync: generated {Added}, kept {Kept}, removed {Removed} (updated {Updated}, adopted {Adopted})",
                result.Added, result.Kept, result.Removed, result.Updated, result.Adopted);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false; // shutting down
        }
        catch (Exception ex)
        {
            logger.LogError("SessionSync: scheduled session sync failed ({ExceptionType})", ex.GetType().Name);
            await RecordFailureAsync(ex);
            return false;
        }
    }

    private async Task RecordFailureAsync(Exception ex)
    {
        var code = HoldExpiryService.SanitizeErrorCode(ex);
        var now = DateTime.UtcNow;
        if (code == _lastFailureCode && now - _lastFailureAuditUtc < TimeSpan.FromMinutes(5)) return;
        _lastFailureCode = code;
        _lastFailureAuditUtc = now;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var audit = new AuditService(db, user: null, logger: logger);
            var entry = audit.RecordSystem(AuditActions.SessionSyncFailed, "BackgroundJob", "session_sync",
                AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["job"] = "session_sync", ["errorCode"] = code });
            await audit.TrySaveStandaloneAsync(entry);
        }
        catch (Exception auditEx)
        {
            logger.LogError("Background failure audit write failed for session_sync ({ExceptionType})", auditEx.GetType().Name);
        }
    }
}
