using System.Collections.Concurrent;
using System.Data;
using EhGezly.Api.Data;
using EhGezly.Api.Hubs;
using EhGezly.Api.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EhGezly.Api.Services;

public sealed class QueueDisplayOptions
{
    public int PairingCodeMinutes { get; set; } = 5;
    public int TokenHours { get; set; } = 12;
    public int UpcomingCount { get; set; } = 5;

    public static void Validate(QueueDisplayOptions value)
    {
        if (value.PairingCodeMinutes is < 1 or > 30)
            throw new InvalidOperationException("Queue:Display:PairingCodeMinutes must be between 1 and 30.");
        if (value.TokenHours is < 1 or > 72)
            throw new InvalidOperationException("Queue:Display:TokenHours must be between 1 and 72.");
        if (value.UpcomingCount is < 0 or > 10)
            throw new InvalidOperationException("Queue:Display:UpcomingCount must be between 0 and 10.");
    }
}

/// <summary>
/// In-process registry of live display connections (single-instance, like the Round 6B
/// realtime fan-out). Used to disconnect revoked or expired displays from broadcasts.
/// </summary>
public sealed class QueueDisplayConnections
{
    private readonly ConcurrentDictionary<string, int> _byConnection = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<string, byte>> _byDevice = new();

    public void Add(int deviceId, string connectionId)
    {
        if (deviceId <= 0 || string.IsNullOrEmpty(connectionId)) return;
        var previous = _byConnection.AddOrUpdate(connectionId, deviceId, (_, existing) => deviceId);
        if (previous != deviceId && _byDevice.TryGetValue(previous, out var oldSet))
        {
            oldSet.TryRemove(connectionId, out _);
            if (oldSet.IsEmpty) _byDevice.TryRemove(previous, out _);
        }
        _byDevice.GetOrAdd(deviceId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal))
            .TryAdd(connectionId, 0);
    }

    public void Remove(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return;
        if (!_byConnection.TryRemove(connectionId, out var deviceId)) return;
        if (_byDevice.TryGetValue(deviceId, out var set))
        {
            set.TryRemove(connectionId, out _);
            if (set.IsEmpty) _byDevice.TryRemove(deviceId, out _);
        }
    }

    public IReadOnlyList<string> ConnectionsForDevice(int deviceId) =>
        _byDevice.TryGetValue(deviceId, out var set) ? set.Keys.ToArray() : Array.Empty<string>();

    public IReadOnlyList<(int DeviceId, string ConnectionId)> ConnectionsForDevices(IEnumerable<int> deviceIds)
    {
        var result = new List<(int, string)>();
        foreach (var deviceId in deviceIds)
        {
            if (!_byDevice.TryGetValue(deviceId, out var set)) continue;
            foreach (var connectionId in set.Keys) result.Add((deviceId, connectionId));
        }
        return result;
    }
}

public sealed record DisplayPairingCreated(int DeviceId, string Code, DateTime ExpiresAtUtc);
public sealed record DisplayPairResult(string Token, DateTime ExpiresAtUtc, int SessionId);
public sealed record DisplayPruneResult(bool GroupSafe, IReadOnlyList<string> ActiveConnectionIds);

/// <summary>
/// Round 6E waiting-room display lifecycle: staff-created short-lived single-use pairing codes,
/// opaque session-scoped display tokens with expiry/revocation, and live-connection cleanup.
/// </summary>
public sealed class QueueDisplayService(
    AppDbContext db,
    TimeProvider clock,
    IOptions<QueueDisplayOptions> options,
    IHubContext<QueueHub> hub,
    QueueDisplayConnections connections,
    ILogger<QueueDisplayService> logger)
{
    private QueueDisplayOptions Options => options.Value;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<DisplayPairingCreated> CreatePairingAsync(int sessionId, int actorUserId, string? label,
        string? roomLabel, AuditService audit, CancellationToken ct = default)
    {
        var cleanLabel = Clean(label, 60, "invalid_display_label");
        var cleanRoom = roomLabel is null ? null : Clean(roomLabel, 40, "invalid_room_label");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var queue = await new QueueService(db, clock).GetOrCreateAsync(sessionId, ct);
            if (cleanRoom is not null) queue.DisplayRoomLabel = cleanRoom.Length == 0 ? null : cleanRoom;

            var code = QueueDisplayAuthentication.NewPairingCode();
            var codeHash = QueueDisplayAuthentication.Hash(code);
            while (await db.QueueDisplayDevices.AnyAsync(x => x.PairingCodeHash == codeHash, ct))
            {
                code = QueueDisplayAuthentication.NewPairingCode();
                codeHash = QueueDisplayAuthentication.Hash(code);
            }
            var now = Now;
            var device = new QueueDisplayDevice
            {
                DoctorSessionId = sessionId,
                Label = cleanLabel,
                CreatedByUserId = actorUserId,
                CreatedAtUtc = now,
                PairingCodeHash = codeHash,
                PairingExpiresAtUtc = now.AddMinutes(Options.PairingCodeMinutes)
            };
            db.QueueDisplayDevices.Add(device);
            await db.SaveChangesAsync(ct);
            audit.Record(AuditActions.QueueDisplayPairingCreated, "QueueDisplayDevice", device.Id.ToString(),
                AuditOutcomes.Success, new Dictionary<string, object?> { ["sessionId"] = sessionId });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new DisplayPairingCreated(device.Id, code, device.PairingExpiresAtUtc);
        }
        catch (ApiException) { await tx.RollbackAsync(ct); throw; }
        catch (DbUpdateException) { await tx.RollbackAsync(ct); throw new ApiException(409, "display_pairing_conflict"); }
    }

    public async Task<DisplayPairResult> PairAsync(string? code, AuditService audit, CancellationToken ct = default)
    {
        var normalized = QueueDisplayAuthentication.NormalizePairingCode(code);
        if (normalized.Length != 8) throw new ApiException(400, "invalid_pairing_code");
        var codeHash = QueueDisplayAuthentication.Hash(normalized);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var now = Now;
            var device = await db.QueueDisplayDevices.Include(x => x.DoctorSession)
                .SingleOrDefaultAsync(x => x.PairingCodeHash == codeHash, ct);
            if (device is null || device.PairingConsumedAtUtc is not null || device.RevokedAtUtc is not null ||
                device.PairingExpiresAtUtc <= now || !device.DoctorSession.IsActive)
                throw new ApiException(400, "invalid_pairing_code");

            string token;
            string tokenHash;
            do
            {
                token = QueueDisplayAuthentication.NewToken();
                tokenHash = QueueDisplayAuthentication.Hash(token);
            } while (await db.QueueDisplayDevices.AnyAsync(x => x.TokenHash == tokenHash, ct));

            device.TokenHash = tokenHash;
            device.TokenIssuedAtUtc = now;
            device.PairingConsumedAtUtc = now;
            device.ExpiresAtUtc = now.AddHours(Options.TokenHours);
            await db.SaveChangesAsync(ct);
            audit.RecordAnonymous(AuditActions.QueueDisplayPaired, "QueueDisplayDevice", device.Id.ToString(),
                AuditOutcomes.Success, new Dictionary<string, object?> { ["sessionId"] = device.DoctorSessionId });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new DisplayPairResult(token, device.ExpiresAtUtc!.Value, device.DoctorSessionId);
        }
        catch (ApiException) { await tx.RollbackAsync(ct); throw; }
        catch (DbUpdateException) { await tx.RollbackAsync(ct); throw new ApiException(400, "invalid_pairing_code"); }
    }

    public async Task<IReadOnlyList<object>> ListAsync(int sessionId, CancellationToken ct = default)
    {
        var rows = await db.QueueDisplayDevices.AsNoTracking()
            .Where(x => x.DoctorSessionId == sessionId)
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .ToListAsync(ct);
        var now = Now;
        return rows.Select(x => (object)new
        {
            id = x.Id,
            label = x.Label,
            createdAtUtc = x.CreatedAtUtc,
            pairedAtUtc = x.TokenIssuedAtUtc,
            expiresAtUtc = x.ExpiresAtUtc,
            revokedAtUtc = x.RevokedAtUtc,
            lastSeenAtUtc = x.LastSeenAtUtc,
            status = x.RevokedAtUtc is not null ? "Revoked"
                : x.TokenIssuedAtUtc is null ? (x.PairingExpiresAtUtc <= now ? "Expired" : "Pending")
                : x.ExpiresAtUtc is not null && x.ExpiresAtUtc > now ? "Active" : "Expired"
        }).ToArray();
    }

    public async Task<object> RevokeAsync(int sessionId, int deviceId, AuditService audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var device = await db.QueueDisplayDevices
                .SingleOrDefaultAsync(x => x.Id == deviceId && x.DoctorSessionId == sessionId, ct)
                ?? throw new ApiException(404, "display_not_found");
            if (device.RevokedAtUtc is null)
            {
                device.RevokedAtUtc = Now;
                audit.Record(AuditActions.QueueDisplayRevoked, "QueueDisplayDevice", device.Id.ToString(),
                    AuditOutcomes.Success, new Dictionary<string, object?> { ["sessionId"] = sessionId });
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            // Stop live delivery immediately after the revocation commits (best effort).
            await DisconnectDeviceAsync(deviceId, sessionId, ct);
            return new
            {
                id = device.Id,
                label = device.Label,
                createdAtUtc = device.CreatedAtUtc,
                pairedAtUtc = device.TokenIssuedAtUtc,
                expiresAtUtc = device.ExpiresAtUtc,
                revokedAtUtc = device.RevokedAtUtc,
                lastSeenAtUtc = device.LastSeenAtUtc,
                status = "Revoked"
            };
        }
        catch (ApiException) { await tx.RollbackAsync(ct); throw; }
        catch (DbUpdateException) { await tx.RollbackAsync(ct); throw new ApiException(409, "display_revoke_conflict"); }
    }

    public async Task<object?> GetSnapshotAsync(int sessionId, CancellationToken ct = default)
    {
        // Read-only: a display never creates queue rows. Returns an idle snapshot when the
        // session has not opened a queue yet.
        return await QueueRealtimePayloads.BuildDisplaySnapshotAsync(db, sessionId, Options.UpcomingCount, ct, clock);
    }

    public async Task DisconnectDeviceAsync(int deviceId, int sessionId, CancellationToken ct = default)
    {
        foreach (var connectionId in connections.ConnectionsForDevice(deviceId))
        {
            connections.Remove(connectionId);
            try { await hub.Groups.RemoveFromGroupAsync(connectionId, QueueGroups.Display(sessionId), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Display group removal failed for device {DeviceId} ({ErrorType}).",
                    deviceId, ex.GetType().Name);
            }
            await SendAccessRevokedAsync(connectionId);
        }
    }

    /// <summary>
    /// Removes connections whose display token expired or was revoked before a broadcast.
    /// GroupSafe is false when any stale connection could not be removed from the group, so the
    /// dispatcher falls back to sending to the verified active connection list only.
    /// </summary>
    public async Task<DisplayPruneResult> PruneSessionConnectionsAsync(int sessionId, CancellationToken ct = default)
    {
        var now = Now;
        var devices = await db.QueueDisplayDevices.AsNoTracking()
            .Where(x => x.DoctorSessionId == sessionId)
            .Select(x => new
            {
                x.Id, x.TokenHash, x.PairingConsumedAtUtc, x.RevokedAtUtc, x.ExpiresAtUtc,
                SessionActive = x.DoctorSession.IsActive
            })
            .ToListAsync(ct);
        var active = devices
            .Where(x => x.SessionActive && x.TokenHash is not null && x.PairingConsumedAtUtc is not null &&
                        x.RevokedAtUtc is null && x.ExpiresAtUtc is not null && x.ExpiresAtUtc > now)
            .Select(x => x.Id).ToHashSet();

        var groupSafe = true;
        var activeConnections = new List<string>();
        foreach (var (deviceId, connectionId) in connections.ConnectionsForDevices(devices.Select(x => x.Id)))
        {
            if (active.Contains(deviceId))
            {
                activeConnections.Add(connectionId);
                continue;
            }
            connections.Remove(connectionId);
            try
            {
                await hub.Groups.RemoveFromGroupAsync(connectionId, QueueGroups.Display(sessionId), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                groupSafe = false;
                logger.LogWarning("Display group cleanup failed for session {SessionId} ({ErrorType}).",
                    sessionId, ex.GetType().Name);
            }
            await SendAccessRevokedAsync(connectionId);
        }
        return new DisplayPruneResult(groupSafe, activeConnections);
    }

    private async Task SendAccessRevokedAsync(string connectionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await hub.Clients.Client(connectionId)
                .SendAsync(QueueRealtimeEvents.DisplayAccessRevoked, new { reason = "access_revoked" }, timeout.Token);
        }
        catch (Exception ex)
        {
            // Connection may already be gone; sanitized log only.
            logger.LogDebug("Display revocation notice skipped ({ErrorType}).", ex.GetType().Name);
        }
    }

    private static string Clean(string? value, int maxLength, string errorCode)
    {
        var trimmed = (value ?? "").Trim();
        if (trimmed.Length > maxLength) throw new ApiException(400, errorCode);
        return trimmed;
    }
}
