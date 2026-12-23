using EhGezly.Api.Data;

namespace EhGezly.Api.Services;

/// <summary>
/// Periodic sweep (like usp_ExpirePendingHolds + Hangfire in the V2.1 design) that cancels
/// pending online-payment holds once HoldExpiresAt has passed. Enabled unless
/// BackgroundJobs=false is set in configuration.
/// Each expired hold is audited atomically by SchedulingService.ExpireHoldsAsync (System actor);
/// repeated failures are recorded with a sanitized classification, throttled to avoid spam.
/// </summary>
public class HoldExpiryService(
    IServiceScopeFactory scopes,
    IConfiguration config,
    ILogger<HoldExpiryService> logger) : BackgroundService
{
    private DateTime _lastFailureAuditUtc = DateTime.MinValue;
    private string? _lastFailureCode;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("BackgroundJobs", true)) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!config.GetValue("BackgroundJobs", true)) return; // re-read: kill switch applies live
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var expired = await SchedulingService.ExpireHoldsAsync(db, "background_sweep");
                if (expired > 0) logger.LogInformation("Expired {Count} pending payment hold(s)", expired);
                _lastFailureCode = null;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Pending-hold expiry sweep failed ({ExceptionType})", ex.GetType().Name);
                await RecordFailureAsync("hold_expiry_sweep", AuditActions.HoldExpiryFailed, ex);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(
                    config.GetValue("HoldExpiry:IntervalSeconds", 30), 10, 600)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RecordFailureAsync(string job, string action, Exception ex)
    {
        var code = SanitizeErrorCode(ex);
        var now = DateTime.UtcNow;
        if (code == _lastFailureCode && now - _lastFailureAuditUtc < TimeSpan.FromMinutes(5)) return;
        _lastFailureCode = code;
        _lastFailureAuditUtc = now;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var audit = new AuditService(db, user: null, logger: logger);
            var entry = audit.RecordSystem(action, "BackgroundJob", job, AuditOutcomes.Failure,
                new Dictionary<string, object?> { ["job"] = job, ["errorCode"] = code });
            await audit.TrySaveStandaloneAsync(entry);
        }
        catch (Exception auditEx)
        {
            // Never silent: the failure to audit a background failure is logged as an error.
            logger.LogError("Background failure audit write failed for {Job} ({ExceptionType})", job, auditEx.GetType().Name);
        }
    }

    internal static string SanitizeErrorCode(Exception ex)
    {
        return ex is Microsoft.EntityFrameworkCore.DbUpdateException or Microsoft.Data.Sqlite.SqliteException
            ? "database_error" : "job_error";
    }
}
