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
public class AuditLogsController(AppDbContext db) : ControllerBase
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

    private static JsonElement? ParseDetails(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
