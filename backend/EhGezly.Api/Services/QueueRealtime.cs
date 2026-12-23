using System.Threading.Channels;
using EhGezly.Api.Data;
using EhGezly.Api.Hubs;
using EhGezly.Api.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EhGezly.Api.Services;

/// <summary>SignalR group names. Staff, patient and display groups are always separate.</summary>
public static class QueueGroups
{
    public static string Staff(int sessionId) => $"queue:staff:{sessionId}";
    public static string Patient(int appointmentId) => $"queue:patient:{appointmentId}";
    public static string Display(int sessionId) => $"queue:display:{sessionId}";
}

/// <summary>Client method names. Staff, patient and display payloads never share an event.</summary>
public static class QueueRealtimeEvents
{
    public const string StaffUpdated = "staffQueueUpdated";
    public const string PatientUpdated = "patientQueueUpdated";
    public const string DisplayUpdated = "displayQueueUpdated";
    public const string DisplayAccessRevoked = "displayAccessRevoked";
}

public interface IQueueUpdatePublisher
{
    /// <summary>Non-blocking, best-effort enqueue after a queue transaction commits.</summary>
    void Publish(int sessionId);
}

/// <summary>
/// Bounded in-process fan-out queue. Single-instance only (no Redis/backplane in Round 6B):
/// the database remains the source of truth and clients reconcile via REST snapshots.
/// </summary>
public sealed class QueueUpdatePublisher : IQueueUpdatePublisher
{
    public const int Capacity = 2048;
    private readonly Channel<int> _channel = Channel.CreateBounded<int>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false
    });

    public ChannelReader<int> Reader => _channel.Reader;

    public void Publish(int sessionId)
    {
        if (sessionId <= 0) return;
        // DropOldest keeps the producer non-blocking; clients that miss a version detect the
        // gap and fetch a REST snapshot. Never throws to callers.
        _channel.Writer.TryWrite(sessionId);
    }
}

/// <summary>
/// Drains committed queue change notifications and broadcasts privacy-safe updates.
/// Runs outside the request/transaction path so a slow or failing transport can never
/// roll back or delay a committed database/HTTP operation.
/// </summary>
public sealed class QueueRealtimeDispatcher(
    IServiceScopeFactory scopeFactory,
    IHubContext<QueueHub> hub,
    QueueUpdatePublisher publisher,
    TimeProvider clock,
    ILogger<QueueRealtimeDispatcher> logger) : BackgroundService
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var sessionId in publisher.Reader.ReadAllAsync(stoppingToken))
                await BroadcastAsync(sessionId, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
    }

    private async Task BroadcastAsync(int sessionId, CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var displayOptions = scope.ServiceProvider.GetRequiredService<IOptions<QueueDisplayOptions>>().Value;
            var update = await QueueRealtimePayloads.BuildSessionAsync(db, sessionId,
                displayOptions.UpcomingCount, stoppingToken, clock);
            if (update is null) return;

            await SendSafeAsync(hub.Clients.Group(QueueGroups.Staff(sessionId)),
                QueueRealtimeEvents.StaffUpdated, update.Staff, sessionId, stoppingToken);
            foreach (var patient in update.Patients)
                await SendSafeAsync(hub.Clients.Group(QueueGroups.Patient(patient.AppointmentId)),
                    QueueRealtimeEvents.PatientUpdated, patient.Payload, sessionId, stoppingToken);

            // Round 6E display group: prune expired/revoked connections first, then broadcast the
            // separate display DTO. If pruning could not remove a stale connection from the
            // group, fall back to the verified active connection list only.
            try
            {
                var displays = scope.ServiceProvider.GetRequiredService<QueueDisplayService>();
                var prune = await displays.PruneSessionConnectionsAsync(sessionId, stoppingToken);
                if (prune.GroupSafe)
                    await SendSafeAsync(hub.Clients.Group(QueueGroups.Display(sessionId)),
                        QueueRealtimeEvents.DisplayUpdated, update.Display, sessionId, stoppingToken);
                else if (prune.ActiveConnectionIds.Count > 0)
                    await SendSafeAsync(hub.Clients.Clients(prune.ActiveConnectionIds),
                        QueueRealtimeEvents.DisplayUpdated, update.Display, sessionId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Queue display broadcast failed for session {SessionId} ({ErrorType}).",
                    sessionId, ex.GetType().Name);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Sanitized: no payload, token or patient data in logs.
            logger.LogWarning("Queue realtime broadcast failed for session {SessionId} ({ErrorType}).",
                sessionId, ex.GetType().Name);
        }
    }

    private async Task SendSafeAsync(IClientProxy clients, string method, object payload, int sessionId,
        CancellationToken stoppingToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(SendTimeout);
            await clients.SendAsync(method, payload, timeout.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // One slow/failed group must not block other groups or the dispatcher loop.
            logger.LogWarning("Queue realtime send failed for session {SessionId} ({ErrorType}).",
                sessionId, ex.GetType().Name);
        }
    }
}

public sealed record PatientRealtimeUpdate(int AppointmentId, object Payload);
public sealed record SessionRealtimeUpdate(object Staff, IReadOnlyList<PatientRealtimeUpdate> Patients, object Display);

/// <summary>
/// Single source for privacy-safe realtime and patient projections. Neither shape ever
/// includes names, phones, emails, visit reasons, notes, payments or other patients' rows.
/// </summary>
public static class QueueRealtimePayloads
{
    public static async Task<bool> PatientOwnsAppointmentAsync(AppDbContext db, int appointmentId, int userId,
        CancellationToken ct = default) =>
        await db.Appointments.AsNoTracking()
            .AnyAsync(x => x.AppointmentID == appointmentId && x.Patient.OwnerUserID == userId, ct);

    public static async Task<object?> BuildStaffSnapshotAsync(AppDbContext db, int sessionId,
        CancellationToken ct = default)
    {
        var update = await BuildSessionAsync(db, sessionId, ct);
        return update?.Staff;
    }

    public static async Task<object?> BuildPatientEntryPayloadAsync(AppDbContext db, int appointmentId,
        int? ownerUserId = null, CancellationToken ct = default)
    {
        var query = db.QueueEntries.AsNoTracking()
            .Include(x => x.SessionQueue)
            .Include(x => x.Appointment)
            .Where(x => x.AppointmentId == appointmentId);
        if (ownerUserId is not null)
            query = query.Where(x => x.Appointment.Patient.OwnerUserID == ownerUserId);
        var entry = await query.SingleOrDefaultAsync(ct);
        if (entry is null) return null;
        // Separate projection query: no-tracking Include cycles (queue -> entries -> queue) are
        // rejected by EF Core, so load the sibling rows explicitly for ordering/counts.
        var entries = await db.QueueEntries.AsNoTracking().Include(x => x.Appointment)
            .Where(x => x.SessionQueueId == entry.SessionQueueId).ToListAsync(ct);
        return PatientPayload(entry, entry.SessionQueue, entries);
    }

    public static async Task<SessionRealtimeUpdate?> BuildSessionAsync(AppDbContext db, int sessionId,
        CancellationToken ct = default) => await BuildSessionAsync(db, sessionId, 5, ct);

    public static async Task<SessionRealtimeUpdate?> BuildSessionAsync(AppDbContext db, int sessionId,
        int displayUpcomingCount, CancellationToken ct = default, TimeProvider? clock = null)
    {
        var queue = await db.SessionQueues.AsNoTracking()
            .Include(x => x.DoctorSession).ThenInclude(x => x.DoctorClinic).ThenInclude(x => x.Doctor).ThenInclude(x => x.User)
            .Include(x => x.DoctorSession).ThenInclude(x => x.DoctorClinic).ThenInclude(x => x.Clinic)
            .SingleOrDefaultAsync(x => x.DoctorSessionId == sessionId, ct);
        if (queue is null) return null;
        var entries = await db.QueueEntries.AsNoTracking().Include(x => x.Appointment)
            .Where(x => x.SessionQueueId == queue.Id).ToListAsync(ct);
        var ordered = entries.OrderBy(x => x.TicketNumber).ToList();
        var current = entries.FirstOrDefault(x => x.Status == ClinicQueueStates.InConsultation)
            ?? entries.FirstOrDefault(x => x.Status == ClinicQueueStates.Called);
        var waiting = OrderWaiting(entries);

        var staff = new
        {
            sessionId = queue.DoctorSessionId,
            queueVersion = queue.Version,
            status = queue.Status,
            nextTicketNumber = queue.NextTicketNumber,
            currentTicketNumber = current?.TicketNumber,
            waitingCount = waiting.Count,
            generatedAtUtc = DateTime.UtcNow,
            entries = ordered.Select(x => new
            {
                id = x.Id, ticketNumber = x.TicketNumber, status = x.Status,
                appointmentId = x.AppointmentId, joinedAtUtc = x.JoinedAtUtc
            }).ToArray()
        };

        var patients = ordered
            .Select(entry => new PatientRealtimeUpdate(entry.AppointmentId, PatientPayload(entry, queue, entries)))
            .ToList();

        var display = BuildDisplayPayload(queue, entries, current, waiting, displayUpcomingCount, clock);

        return new SessionRealtimeUpdate(staff, patients, display);
    }

    /// <summary>
    /// Round 6E display snapshot. Returns null only if the session no longer exists; a session
    /// without a queue row yields an idle NotStarted payload with queueVersion 0.
    /// </summary>
    public static async Task<object?> BuildDisplaySnapshotAsync(AppDbContext db, int sessionId,
        int upcomingCount = 5, CancellationToken ct = default, TimeProvider? clock = null)
    {
        var queue = await db.SessionQueues.AsNoTracking()
            .Include(x => x.DoctorSession).ThenInclude(x => x.DoctorClinic).ThenInclude(x => x.Doctor).ThenInclude(x => x.User)
            .Include(x => x.DoctorSession).ThenInclude(x => x.DoctorClinic).ThenInclude(x => x.Clinic)
            .SingleOrDefaultAsync(x => x.DoctorSessionId == sessionId, ct);
        if (queue is not null)
        {
            var entries = await db.QueueEntries.AsNoTracking().Include(x => x.Appointment)
                .Where(x => x.SessionQueueId == queue.Id).ToListAsync(ct);
            var current = entries.FirstOrDefault(x => x.Status == ClinicQueueStates.InConsultation)
                ?? entries.FirstOrDefault(x => x.Status == ClinicQueueStates.Called);
            return BuildDisplayPayload(queue, entries, current, OrderWaiting(entries), upcomingCount, clock);
        }

        var session = await db.DoctorSessions.AsNoTracking()
            .Include(x => x.DoctorClinic).ThenInclude(x => x.Doctor).ThenInclude(x => x.User)
            .Include(x => x.DoctorClinic).ThenInclude(x => x.Clinic)
            .SingleOrDefaultAsync(x => x.SessionID == sessionId, ct);
        if (session is null) return null;
        return DisplayPayload(sessionId, 0, ClinicQueueStates.NotStarted, session.CreatedAt,
            session.DoctorClinic.Clinic.Name, session.DoctorClinic.Doctor.User.FullName, null, null, null,
            Array.Empty<int>());
    }

    private static List<QueueEntry> OrderWaiting(IEnumerable<QueueEntry> entries) => entries
        .Where(x => x.Status == ClinicQueueStates.Waiting)
        .OrderBy(x => x.Appointment.AppointmentTime).ThenBy(x => x.JoinedAtUtc)
        .ThenBy(x => x.TicketNumber).ToList();

    private static object BuildDisplayPayload(SessionQueue queue, IReadOnlyList<QueueEntry> entries,
        QueueEntry? current, IReadOnlyList<QueueEntry> waiting, int upcomingCount, TimeProvider? clock = null)
    {
        var limit = Math.Clamp(upcomingCount, 0, 10);
        var session = queue.DoctorSession;
        var now = CairoTime.FromUtc((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
        var sessionExpired = session.SessionDate < DateOnly.FromDateTime(now) ||
            (session.SessionDate == DateOnly.FromDateTime(now) &&
             now.TimeOfDay >= session.EndTime.ToTimeSpan());
        var status = sessionExpired ? ClinicQueueStates.Closed : queue.Status;
        // A paused, closed, or elapsed session is not a live call board. Keep only its safe
        // status/labels/version; suppress active ticket numbers to avoid misleading patients.
        var live = status == ClinicQueueStates.Open;
        var upcoming = live ? waiting.Take(limit).Select(x => x.TicketNumber).ToArray() : Array.Empty<int>();
        return DisplayPayload(queue.DoctorSessionId, queue.Version, status,
            LatestTimestamp(queue, entries),
            session.DoctorClinic.Clinic.Name,
            session.DoctorClinic.Doctor.User.FullName,
            queue.DisplayRoomLabel, live ? current?.TicketNumber : null, live ? current?.Status : null, upcoming);
    }

    /// <summary>Explicit display projection: no patient/appointment/entry IDs and no PII.</summary>
    private static object DisplayPayload(int sessionId, long queueVersion, string queueStatus, DateTime updatedAtUtc,
        string clinicName, string doctorName, string? roomLabel, int? currentTicketNumber, string? currentEntryStatus,
        int[] upcomingTicketNumbers) => new
    {
        sessionId,
        queueVersion,
        queueStatus,
        updatedAtUtc,
        clinicName,
        doctorName,
        roomLabel,
        currentTicketNumber,
        currentEntryStatus,
        upcomingTicketNumbers
    };

    private static DateTime LatestTimestamp(SessionQueue queue, IEnumerable<QueueEntry> entries)
    {
        DateTime latest = queue.CreatedAtUtc;
        void Consider(DateTime? value)
        {
            if (value is not null && value.Value > latest) latest = value.Value;
        }
        Consider(queue.OpenedAtUtc);
        Consider(queue.PausedAtUtc);
        Consider(queue.ClosedAtUtc);
        foreach (var entry in entries)
        {
            Consider(entry.JoinedAtUtc);
            Consider(entry.CalledAtUtc);
            Consider(entry.ConsultationStartedAtUtc);
            Consider(entry.ConsultationCompletedAtUtc);
            Consider(entry.SkippedAtUtc);
            Consider(entry.LastRecalledAtUtc);
        }
        return latest;
    }

    private static object PatientPayload(QueueEntry entry, SessionQueue queue, IReadOnlyList<QueueEntry> entries)
    {
        var current = entries.FirstOrDefault(x => x.Status == ClinicQueueStates.InConsultation)
            ?? entries.FirstOrDefault(x => x.Status == ClinicQueueStates.Called);
        var waiting = entries.Where(x => x.Status == ClinicQueueStates.Waiting)
            .OrderBy(x => x.Appointment.AppointmentTime).ThenBy(x => x.JoinedAtUtc)
            .ThenBy(x => x.TicketNumber).ToList();
        var ownIndex = waiting.FindIndex(x => x.Id == entry.Id);
        var ahead = ownIndex < 0 ? 0 : ownIndex;
        var updatedAtUtc = new[]
        {
            entry.JoinedAtUtc, entry.CalledAtUtc, entry.ConsultationStartedAtUtc,
            entry.ConsultationCompletedAtUtc, entry.SkippedAtUtc, entry.LastRecalledAtUtc
        }.Max();
        return new
        {
            appointmentId = entry.AppointmentId,
            ticketNumber = entry.TicketNumber,
            status = entry.Status,
            queueStatus = queue.Status,
            queueVersion = queue.Version,
            currentTicketNumber = current?.TicketNumber,
            patientsAhead = ahead,
            updatedAtUtc
        };
    }
}
