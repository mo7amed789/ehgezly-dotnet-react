using EhGezly.Api.Data;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EhGezly.Api.Controllers;

/// <summary>
/// Round 6E waiting-room display endpoints. Pairing exchanges a staff-issued short-lived code
/// for an opaque session-scoped display token. Snapshot is display-token-only and returns the
/// separate display DTO (no staff/patient payloads, no PII). Tokens/codes are never logged.
/// </summary>
[ApiController]
[Route("api/display")]
public sealed class DisplayController(AppDbContext db, QueueDisplayService displays) : ControllerBase
{
    private AuditService Audit => AuditService.ForHttp(db, HttpContext);

    // Browser-only exchange: no reusable credential is ever returned to JavaScript.
    [HttpPost("session")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [Consumes("application/json")]
    public async Task<IActionResult> PairSession([FromBody] DisplayPairRequest request)
    {
        var origin = Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !string.Equals(origin,
                $"{Request.Scheme}://{Request.Host}", StringComparison.OrdinalIgnoreCase))
            return StatusCode(403, new { error = "display_access_denied" });
        try
        {
            var paired = await displays.PairAsync(request?.Code, Audit, HttpContext.RequestAborted);
            Response.Headers.CacheControl = "no-store";
            Response.Cookies.Append(QueueDisplayAuthentication.CookieName, paired.Token, new CookieOptions
            {
                HttpOnly = true, Secure = Request.IsHttps, SameSite = SameSiteMode.Strict,
                Path = "/", IsEssential = true, Expires = new DateTimeOffset(paired.ExpiresAtUtc, TimeSpan.Zero)
            });
            return Ok(new { sessionId = paired.SessionId, expiresAtUtc = paired.ExpiresAtUtc });
        }
        catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
    }

    [HttpGet("session")]
    [Authorize(AuthenticationSchemes = QueueDisplayAuthentication.Scheme, Roles = QueueDisplayAuthentication.Role)]
    public async Task<IActionResult> Session()
    {
        if (!QueueDisplayAuthentication.TryReadClaims(User, out var deviceId, out var sessionId))
            return Unauthorized(new { error = "display_access_denied" });
        var device = await db.QueueDisplayDevices.FindAsync(new object[] { deviceId }, HttpContext.RequestAborted);
        Response.Headers.CacheControl = "no-store";
        return Ok(new { sessionId, expiresAtUtc = device!.ExpiresAtUtc });
    }

    [HttpDelete("session")]
    [AllowAnonymous]
    public IActionResult EndSession()
    {
        Response.Cookies.Delete(QueueDisplayAuthentication.CookieName, new CookieOptions
        {
            HttpOnly = true, Secure = Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/"
        });
        Response.Headers.CacheControl = "no-store";
        return NoContent();
    }

    [HttpPost("pair")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Pair([FromBody] DisplayPairRequest request)
    {
        try
        {
            var paired = await displays.PairAsync(request?.Code, Audit, HttpContext.RequestAborted);
            return Ok(new
            {
                token = paired.Token,
                expiresAtUtc = paired.ExpiresAtUtc,
                sessionId = paired.SessionId
            });
        }
        catch (ApiException ex)
        {
            return StatusCode(ex.Status, new { error = ex.Message });
        }
    }

    [HttpGet("snapshot")]
    [Authorize(AuthenticationSchemes = QueueDisplayAuthentication.Scheme, Roles = QueueDisplayAuthentication.Role)]
    public async Task<IActionResult> Snapshot()
    {
        Response.Headers.CacheControl = "no-store";
        if (!QueueDisplayAuthentication.TryReadClaims(User, out _, out var sessionId))
            return Unauthorized(new { error = "display_access_denied" });
        var payload = await displays.GetSnapshotAsync(sessionId, HttpContext.RequestAborted);
        return payload is null ? NotFound(new { error = "queue_not_found" }) : Ok(payload);
    }
}

public sealed class DisplayPairRequest
{
    public string? Code { get; set; }
}
