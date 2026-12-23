using System.Security.Claims;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EhGezly.Api.Hubs;

/// <summary>
/// Authenticated queue realtime hub. The database remains authoritative: clients receive
/// versioned privacy-safe updates and reconcile with REST snapshots on reconnect or gaps.
/// Group membership is explicit and verified against the database on every subscribe call.
/// Staff/patient JWTs use the normal bearer scheme; waiting-room displays authenticate with
/// a separate opaque token scheme and may only call SubscribeDisplay for their scoped session.
/// </summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme + "," + QueueDisplayAuthentication.Scheme)]
public sealed class QueueHub(
    AppDbContext db,
    TimeProvider clock,
    ILogger<QueueHub> logger,
    QueueDisplayConnections displayConnections,
    QueueConnectionRegistry registry,
    IOptions<QueueDisplayOptions> displayOptions) : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (QueueDisplayAuthentication.IsDisplayPrincipal(Context.User))
        {
            if (!QueueDisplayAuthentication.TryReadClaims(Context.User, out var deviceId, out var sessionId) ||
                !await QueueDisplayAuthentication.IsActiveDeviceAsync(db, deviceId, sessionId, null,
                    clock.GetUtcNow().UtcDateTime, Context.ConnectionAborted))
            {
                Context.Abort();
                return;
            }
            await base.OnConnectedAsync();
            return;
        }

        // JWT validation already checks IsActive; re-check at connect so a stale token
        // cannot hold a long-lived realtime connection open.
        if (await CurrentActiveUserIdAsync() is null)
        {
            Context.Abort();
            return;
        }
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        displayConnections.Remove(Context.ConnectionId);
        registry.RemoveConnection(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public async Task<object> SubscribeSession(int sessionId)
    {
        // Display tokens are purpose-specific and can never join staff groups.
        if (QueueDisplayAuthentication.IsDisplayPrincipal(Context.User))
            throw new HubException("queue_subscription_forbidden");
        var uid = await RequireActiveUserIdAsync();
        if (!IsStaff(Context.User))
            throw new HubException("queue_subscription_forbidden");

        var session = await db.DoctorSessions
            .Include(x => x.DoctorClinic).ThenInclude(x => x.Doctor)
            .SingleOrDefaultAsync(x => x.SessionID == sessionId);
        if (session is null) throw new HubException("queue_not_found");
        if (!await CanAccessSessionAsync(session, uid))
            throw new HubException("queue_subscription_forbidden");

        // Reuse the queue engine (same rules as REST); creates the queue row on first access.
        await new QueueService(db, clock).GetOrCreateAsync(sessionId);
        if (registry.CountForConnection(Context.ConnectionId) >= 20)
            throw new HubException("queue_subscription_limit");
        await Groups.AddToGroupAsync(Context.ConnectionId, QueueGroups.Staff(sessionId));
        registry.Add(new QueueConnectionRegistry.Subscription(
            Context.ConnectionId, uid, "staff", sessionId, null));
        return await QueueRealtimePayloads.BuildStaffSnapshotAsync(db, sessionId)
            ?? throw new HubException("queue_not_found");
    }

    public async Task UnsubscribeSession(int sessionId)
    {
        registry.Remove(Context.ConnectionId, "staff", sessionId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, QueueGroups.Staff(sessionId));
    }

    public async Task<object> SubscribeAppointment(int appointmentId)
    {
        if (QueueDisplayAuthentication.IsDisplayPrincipal(Context.User))
            throw new HubException("queue_subscription_forbidden");
        var uid = await RequireActiveUserIdAsync();
        // Only the owning patient may join a patient group; staff use session groups.
        if (!Context.User!.IsInRole("Patient"))
            throw new HubException("queue_subscription_forbidden");
        if (!await QueueRealtimePayloads.PatientOwnsAppointmentAsync(db, appointmentId, uid))
            throw new HubException("queue_subscription_forbidden");

        if (registry.CountForConnection(Context.ConnectionId) >= 20)
            throw new HubException("queue_subscription_limit");
        var sessionId = await db.Appointments.AsNoTracking()
            .Where(a => a.AppointmentID == appointmentId).Select(a => a.SessionID)
            .SingleOrDefaultAsync(Context.ConnectionAborted);
        await Groups.AddToGroupAsync(Context.ConnectionId, QueueGroups.Patient(appointmentId));
        registry.Add(new QueueConnectionRegistry.Subscription(
            Context.ConnectionId, uid, "patient", sessionId, appointmentId));
        var payload = await QueueRealtimePayloads.BuildPatientEntryPayloadAsync(db, appointmentId, uid);
        // Subscribing before check-in is allowed; the patient then receives the check-in update.
        return payload ?? new
        {
            appointmentId,
            checkedIn = false,
            status = "NotCheckedIn",
            queueStatus = (string?)null,
            queueVersion = 0,
            ticketNumber = (int?)null,
            currentTicketNumber = (int?)null,
            patientsAhead = (int?)null,
            updatedAtUtc = (DateTime?)null
        };
    }

    public async Task UnsubscribeAppointment(int appointmentId)
    {
        registry.Remove(Context.ConnectionId, "patient", appointmentId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, QueueGroups.Patient(appointmentId));
    }

    /// <summary>
    /// Display-authorized subscription. The token claim fixes the device and session; the
    /// requested sessionId must match it and is re-verified against the database (active,
    /// unexpired, unrevoked) on every call.
    /// </summary>
    public async Task<object> SubscribeDisplay(int sessionId)
    {
        if (!QueueDisplayAuthentication.TryReadClaims(Context.User, out var deviceId, out var claimSessionId) ||
            claimSessionId != sessionId)
            throw new HubException("queue_subscription_forbidden");
        if (!await QueueDisplayAuthentication.IsActiveDeviceAsync(db, deviceId, claimSessionId, sessionId,
                clock.GetUtcNow().UtcDateTime, Context.ConnectionAborted))
        {
            Context.Abort();
            throw new HubException("display_access_denied");
        }

        var payload = await QueueRealtimePayloads.BuildDisplaySnapshotAsync(db, sessionId,
            displayOptions.Value.UpcomingCount, Context.ConnectionAborted, clock);
        if (payload is null) throw new HubException("queue_not_found");

        await Groups.AddToGroupAsync(Context.ConnectionId, QueueGroups.Display(sessionId));
        displayConnections.Add(deviceId, Context.ConnectionId);
        return payload;
    }

    public async Task UnsubscribeDisplay(int sessionId)
    {
        displayConnections.Remove(Context.ConnectionId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, QueueGroups.Display(sessionId));
    }

    private static bool IsStaff(ClaimsPrincipal? user) =>
        user is not null && (user.IsInRole("PlatformAdmin") || user.IsInRole("Doctor") || user.IsInRole("Receptionist"));

    private async Task<int?> CurrentActiveUserIdAsync()
    {
        var idText = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? Context.UserIdentifier;
        var uid = int.TryParse(idText, out var value) ? value : 0;
        if (uid <= 0) return null;
        var row = await db.Users.AsNoTracking()
            .Where(x => x.UserID == uid).Select(x => new { x.IsActive, x.SecurityStamp })
            .SingleOrDefaultAsync();
        // B-02/B-08: stamp rotation revokes hub access too.
        var stamp = Context.User?.FindFirstValue("sst");
        return row is { IsActive: true } && stamp is not null &&
               string.Equals(stamp, row.SecurityStamp, StringComparison.Ordinal) ? uid : null;
    }

    private async Task<int> RequireActiveUserIdAsync()
    {
        var uid = await CurrentActiveUserIdAsync();
        if (uid is null)
        {
            logger.LogWarning("Rejected queue hub invocation for an inactive or unknown account.");
            Context.Abort();
            throw new HubException("account_inactive");
        }
        return uid.Value;
    }

    private async Task<bool> CanAccessSessionAsync(DoctorSession session, int uid)
    {
        var user = Context.User!;
        if (user.IsInRole("PlatformAdmin")) return true;
        // B-28 union scope.
        if (user.IsInRole("Doctor") && session.DoctorClinic.Doctor.UserID == uid &&
            session.DoctorClinic.Doctor.IsActive && session.DoctorClinic.IsActive)
            return true;
        if (user.IsInRole("Receptionist"))
        {
            var clinicIds = await Mapping.ReceptionistClinicIds(db, uid);
            return clinicIds.Contains(session.ClinicID);
        }
        return false;
    }
}
