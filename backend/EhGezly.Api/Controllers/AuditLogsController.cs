using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>
/// Read-only audit trail API (Round 3 Task A). PlatformAdmin only, no write endpoints exist.
/// Filtering and pagination are performed server-side; responses contain only sanitized DTOs.
/// </summary>
[ApiController]
[Route("api/admin/audit-logs")]
[Authorize(Roles = "PlatformAdmin")]
public class AuditLogsController(AppDbContext db, AuditService? audit = null) : ControllerBase
{
    public const int DefaultPageSize = 25;
    public const int MaxPageSize = 100;
    private static readonly Regex FilterPattern = new("^[A-Za-z0-9_.:-]{1,80}$", RegexOptions.Compiled);

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        [FromQuery] string? fromUtc,
        [FromQuery] string? toUtc,
        [FromQuery] int? actorUserId,
        [FromQuery] string? action,
        [FromQuery] string? entityType,
        [FromQuery] string? entityId,
        [FromQuery] string? outcome)
    {
        var currentPage = page ?? 1;
        var size = pageSize ?? DefaultPageSize;
        if (currentPage < 1)
            return BadRequest(new { error = "page يجب أن يكون 1 على الأقل" });
        if (size < 1 || size > MaxPageSize)
            return BadRequest(new { error = $"pageSize يجب أن يكون بين 1 و {MaxPageSize}" });
        if (actorUserId is <= 0)
            return BadRequest(new { error = "actorUserId غير صالح" });

        if (!TryParseUtc(fromUtc, out var from))
            return BadRequest(new { error = "fromUtc غير صالح (استخدم ISO-8601 UTC)" });
        if (!TryParseUtc(toUtc, out var to))
            return BadRequest(new { error = "toUtc غير صالح (استخدم ISO-8601 UTC)" });
        if (from is not null && to is not null && from > to)
            return BadRequest(new { error = "fromUtc يجب أن يكون قبل أو يساوي toUtc" });

        var actionFilter = NormalizeFilter(action, 80);
        var entityTypeFilter = NormalizeFilter(entityType, 60);
        var entityIdFilter = NormalizeFilter(entityId, 64);
        if (actionFilter is null && !string.IsNullOrWhiteSpace(action))
            return BadRequest(new { error = "action غير صالح" });
        if (entityTypeFilter is null && !string.IsNullOrWhiteSpace(entityType))
            return BadRequest(new { error = "entityType غير صالح" });
        if (entityIdFilter is null && !string.IsNullOrWhiteSpace(entityId))
            return BadRequest(new { error = "entityId غير صالح" });

        string? outcomeFilter = null;
        if (!string.IsNullOrWhiteSpace(outcome))
        {
            outcomeFilter = outcome.Trim();
            if (Array.IndexOf(AuditOutcomes.All, outcomeFilter) < 0)
                return BadRequest(new { error = "outcome غير صالح (Success|Failure|Denied)" });
        }

        var q = db.AuditLogs.AsNoTracking();
        if (from is not null) q = q.Where(x => x.OccurredAtUtc >= from.Value);
        if (to is not null) q = q.Where(x => x.OccurredAtUtc <= to.Value);
        if (actorUserId is not null) q = q.Where(x => x.ActorUserId == actorUserId.Value);
        if (actionFilter is not null) q = q.Where(x => x.Action == actionFilter);
        if (entityTypeFilter is not null) q = q.Where(x => x.EntityType == entityTypeFilter);
        if (entityIdFilter is not null) q = q.Where(x => x.EntityId == entityIdFilter);
        if (outcomeFilter is not null) q = q.Where(x => x.Outcome == outcomeFilter);

        var total = await q.CountAsync();
        var totalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)size);
        var skip = (long)(currentPage - 1) * size;
        List<AuditLog> rows = skip >= total
            ? new List<AuditLog>()
            : await q.OrderByDescending(x => x.OccurredAtUtc).ThenByDescending(x => x.Id)
                .Skip((int)skip).Take(size).ToListAsync();

        // B-47: reading the audit trail is itself audited.
        var auditSvc = audit ?? AuditService.ForHttp(db, HttpContext);
        var auditEntry = auditSvc.Record(AuditActions.AuditLogViewed, "AuditLog", "list", AuditOutcomes.Success,
            new Dictionary<string, object?> { ["count"] = rows.Count });
        await auditSvc.TrySaveStandaloneAsync(auditEntry);
        Pagination.SetTotal(HttpContext, total);
        return Ok(new
        {
            page = currentPage,
            pageSize = size,
            total,
            totalPages,
            items = rows.Select(ToDto).ToList(),
        });
    }

    private static bool TryParseUtc(string? raw, out DateTime? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (!DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;
        value = DateTime.SpecifyKind(parsed.UtcDateTime, DateTimeKind.Utc);
        return true;
    }

    private static string? NormalizeFilter(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim();
        if (value.Length > maxLength || !FilterPattern.IsMatch(value)) return null;
        return value;
    }

    private static object ToDto(AuditLog x) => new
    {
        id = x.Id,
        occurredAtUtc = DateTime.SpecifyKind(x.OccurredAtUtc, DateTimeKind.Utc),
        actorUserId = x.ActorUserId,
        actorRole = x.ActorRole,
        action = x.Action,
        entityType = x.EntityType,
        entityId = x.EntityId,
        outcome = x.Outcome,
        correlationId = x.CorrelationId,
        ipAddress = x.IpAddress,
        details = ParseDetails(x.DetailsJson),
    };

    // B-47: re-sanitize on read — legacy rows may contain keys/values that would
    // not pass today's write allowlist. Only known-safe keys and scalar values pass.
    private static readonly HashSet<string> SafeDetailKeys = new(StringComparer.Ordinal)
    {
        "accountFound", "adopted", "added", "amount", "appointmentId", "clinicId", "date",
        "dayOfWeek", "doctorId", "endTime", "endpoint", "entityId", "errorCode", "exceptionId",
        "addendumId", "expiredCount", "isActive", "isAvailable", "isVisible", "job", "kept",
        "maxPatients", "method", "newAppointmentId", "newStatus", "paymentId", "paymentStatus",
        "previousStatus", "refundId", "refundType", "refundedAmount", "removed", "scheduleId",
        "sessionId", "slotDurationMinutes", "startTime", "targetRole", "targetUserId", "trigger",
        "updated", "ticketNumber", "careCaseId", "clinicalNoteId", "followUpId", "version",
        "count", "patientId", "milestoneId", "reopenCount", "previousPriority", "newPriority",
        "changedFields"
    };

    private static object? ParseDetails(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var safe = new Dictionary<string, object?>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!SafeDetailKeys.Contains(prop.Name)) continue;
                safe[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.Number when prop.Value.TryGetInt64(out var n) => n,
                    JsonValueKind.Number => prop.Value.GetDecimal(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    JsonValueKind.String => SanitizeValue(prop.Value.GetString()),
                    _ => null
                };
            }
            return safe;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? SanitizeValue(string? value)
    {
        if (value is null) return null;
        if (value.Length > 80 || value.Contains('@') || value.Contains("eyJ", StringComparison.Ordinal) ||
            value.Any(char.IsControl))
            return "[redacted]";
        return value;
    }
}
