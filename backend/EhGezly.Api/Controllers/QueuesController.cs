using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

[ApiController]
[Route("api/queues")]
[Authorize]
public sealed class QueuesController(AppDbContext db, TimeProvider clock, AuditService? audit = null,
    IQueueUpdatePublisher? realtime = null, QueueWaitEstimateService? estimates = null,
    QueueDisplayService? displays = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private AuditService Audit => audit ?? AuditService.ForHttp(db, HttpContext);
    private QueueService Service => new(db, clock, realtime,
        NoShowProtection.OptionsFrom(HttpContext?.RequestServices));
    private QueueWaitEstimateService Estimates => estimates ?? new(db,
        Microsoft.Extensions.Options.Options.Create(new QueueWaitEstimateOptions()), clock);
    private QueueDisplayService Displays => displays
        ?? HttpContext.RequestServices?.GetService<QueueDisplayService>()
        ?? throw new InvalidOperationException("QueueDisplayService is not available in this context.");

    private async Task<(DoctorSession? Session, bool Exists, bool Allowed)> ResolveSession(int sessionId)
    {
        var session = await db.DoctorSessions.Include(x => x.DoctorClinic).ThenInclude(x => x.Doctor).Include(x => x.DoctorClinic).ThenInclude(x => x.Clinic)
            .SingleOrDefaultAsync(x => x.SessionID == sessionId);
        if (session is null) return (null, false, false);
        if (User.IsInRole("PlatformAdmin")) return (session, true, true);
        // B-28 union: doctor-own OR receptionist-clinic.
        var ownDoctor = User.IsInRole("Doctor") && session.DoctorClinic.Doctor.UserID == Uid &&
                        session.DoctorClinic.Doctor.IsActive && session.DoctorClinic.IsActive &&
                        session.DoctorClinic.Clinic.IsActive;
        var clinicIds = User.IsInRole("Receptionist")
            ? await Mapping.ReceptionistClinicIds(db, Uid) : new List<int>();
        return (session, true, ownDoctor || clinicIds.Contains(session.ClinicID));
    }

    private async Task<(QueueEntry? Entry, bool Exists, bool Allowed)> ResolveEntry(int entryId)
    {
        var entry = await db.QueueEntries.Include(x => x.SessionQueue).ThenInclude(x => x.DoctorSession)
            .ThenInclude(x => x.DoctorClinic).ThenInclude(x => x.Doctor).Include(x => x.SessionQueue).ThenInclude(x => x.DoctorSession).ThenInclude(x => x.DoctorClinic).ThenInclude(x => x.Clinic)
            .SingleOrDefaultAsync(x => x.Id == entryId);
        if (entry is null) return (null, false, false);
        if (User.IsInRole("PlatformAdmin")) return (entry, true, true);
        var dc = entry.SessionQueue.DoctorSession.DoctorClinic;
        var ownDoctor = User.IsInRole("Doctor") && dc.Doctor.UserID == Uid &&
                        dc.Doctor.IsActive && dc.IsActive && dc.Clinic.IsActive;
        var clinicIds = User.IsInRole("Receptionist")
            ? await Mapping.ReceptionistClinicIds(db, Uid) : new List<int>();
        return (entry, true, ownDoctor ||
            clinicIds.Contains(entry.SessionQueue.DoctorSession.ClinicID));
    }

    [HttpGet("sessions/{sessionId:int}")]
    [Authorize(Roles = "PlatformAdmin,Receptionist,Doctor")]
    public async Task<IActionResult> Get(int sessionId)
    {
        var (session, exists, allowed) = await ResolveSession(sessionId);
        if (!exists) return NotFound(new { error = "queue_not_found" });
        if (!allowed) return NotFound(new { error = "queue_not_found" });
        var queue = await Service.GetOrCreateAsync(sessionId);
        var entries = await db.QueueEntries.Include(x => x.Appointment).ThenInclude(x => x.Patient)
            .Where(x => x.SessionQueueId == queue.Id).ToListAsync();
        var estimatesByEntry = await Estimates.ForSessionAsync(session!.DoctorID, session.ClinicID,
            queue, entries, HttpContext.RequestAborted);
        return Ok(new
        {
            id = queue.Id, doctorSessionId = queue.DoctorSessionId, status = queue.Status,
            version = queue.Version, queueVersion = queue.Version, nextTicketNumber = queue.NextTicketNumber,
            currentTicketNumber = entries.FirstOrDefault(x => x.Status == ClinicQueueStates.InConsultation)?.TicketNumber
                ?? entries.FirstOrDefault(x => x.Status == ClinicQueueStates.Called)?.TicketNumber,
            generatedAtUtc = clock.GetUtcNow().UtcDateTime,
            entries = entries.OrderBy(x => x.TicketNumber).Select(x => new
            {
                x.Id, x.TicketNumber, x.Status, appointmentId = x.AppointmentId,
                patientName = x.Appointment.Patient.FullName,
                x.JoinedAtUtc, waitEstimate = estimatesByEntry[x.Id]
            })
        });
    }

    // NOTE: route token is {queueAction}/{entryAction}, not {action}: MVC reserves
    // "action" as a route value and the literal action-name match makes these routes 404.
    private static object QueueDto(SessionQueue q) => new
    {
        id = q.Id, doctorSessionId = q.DoctorSessionId, status = q.Status, version = q.Version,
        nextTicketNumber = q.NextTicketNumber, openedAtUtc = q.OpenedAtUtc, pausedAtUtc = q.PausedAtUtc,
        closedAtUtc = q.ClosedAtUtc
    };

    // Explicit anonymous projection: serializing tracked entities leaks navigation graphs
    // (JSON cycle 500) and risks exposing patient navigation data.
    private static object EntryDto(QueueEntry e) => new
    {
        id = e.Id, appointmentId = e.AppointmentId, ticketNumber = e.TicketNumber, status = e.Status,
        version = e.Version, joinedAtUtc = e.JoinedAtUtc, calledAtUtc = e.CalledAtUtc,
        consultationStartedAtUtc = e.ConsultationStartedAtUtc,
        consultationCompletedAtUtc = e.ConsultationCompletedAtUtc,
        skippedAtUtc = e.SkippedAtUtc, recallCount = e.RecallCount, lastRecalledAtUtc = e.LastRecalledAtUtc
    };

    [HttpPost("sessions/{sessionId:int}/{queueAction}")]
    [Authorize(Roles = "PlatformAdmin,Receptionist,Doctor")]
    public async Task<IActionResult> SetState(int sessionId, string queueAction)
    {
        if (queueAction is not ("open" or "pause" or "resume" or "close")) return BadRequest(new { error = "invalid_queue_action" });
        var (session, exists, allowed) = await ResolveSession(sessionId);
        if (!exists) return NotFound(new { error = "queue_not_found" });
        if (!allowed) return NotFound(new { error = "queue_not_found" });
        if (User.IsInRole("Doctor") && !User.IsInRole("Receptionist") && !User.IsInRole("PlatformAdmin") &&
            queueAction is "open" or "close") return Forbid();
        try { return Ok(QueueDto(await Service.SetStateAsync(sessionId, queueAction, Audit))); }
        catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
    }

    [HttpPost("sessions/{sessionId:int}/call-next")]
    [Authorize(Roles = "PlatformAdmin,Receptionist,Doctor")]
    public async Task<IActionResult> CallNext(int sessionId)
    {
        var (session, exists, allowed) = await ResolveSession(sessionId);
        if (!exists) return NotFound(new { error = "queue_not_found" });
        if (!allowed) return NotFound(new { error = "queue_not_found" });
        try { return Ok(EntryDto(await Service.CallNextAsync(sessionId, Audit))); }
        catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
    }

    [HttpPost("entries/{entryId:int}/{entryAction}")]
    [Authorize(Roles = "PlatformAdmin,Receptionist,Doctor")]
    public async Task<IActionResult> Transition(int entryId, string entryAction)
    {
        if (entryAction is not ("recall" or "start" or "complete" or "skip" or "return" or "no-show"))
            return BadRequest(new { error = "invalid_queue_transition" });
        var (entry, exists, allowed) = await ResolveEntry(entryId);
        if (!exists) return NotFound(new { error = "queue_entry_not_found" });
        if (!allowed) return NotFound(new { error = "queue_not_found" });
        if (User.IsInRole("Doctor") && !User.IsInRole("Receptionist") && !User.IsInRole("PlatformAdmin") &&
            entryAction is "skip" or "return" or "no-show") return Forbid();
        if (User.IsInRole("Receptionist") && !User.IsInRole("Doctor") && !User.IsInRole("PlatformAdmin") &&
            entryAction is "start" or "complete") return Forbid();
        try { return Ok(EntryDto(await Service.TransitionAsync(entryId, entryAction, Audit))); }
        catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
    }

    // ----- Round 6E: staff controls for waiting-room displays (session-scoped) -----

    [HttpPost("sessions/{sessionId:int}/display-pairing")]
    [Authorize(Roles = "PlatformAdmin,Receptionist,Doctor")]
    public async Task<IActionResult> CreateDisplayPairing(int sessionId, [FromBody] DisplayPairingRequest? request)
    {
        var (session, exists, allowed) = await ResolveSession(sessionId);
        if (!exists) return NotFound(new { error = "queue_not_found" });
        if (!allowed) return NotFound(new { error = "queue_not_found" });
        try
        {
            var created = await Displays.CreatePairingAsync(sessionId, Uid, request?.Label, request?.RoomLabel,
                Audit, HttpContext.RequestAborted);
            Response.Headers.CacheControl = "no-store"; // B-37 pairing code response
            return Ok(new
            {
                deviceId = created.DeviceId,
                sessionId,
                code = created.Code,
                expiresAtUtc = created.ExpiresAtUtc
            });
        }
        catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
    }

    [HttpGet("sessions/{sessionId:int}/displays")]
    [Authorize(Roles = "PlatformAdmin,Receptionist,Doctor")]
    public async Task<IActionResult> DisplayDevices(int sessionId)
    {
        var (session, exists, allowed) = await ResolveSession(sessionId);
        if (!exists) return NotFound(new { error = "queue_not_found" });
        if (!allowed) return NotFound(new { error = "queue_not_found" });
        return Ok(await Displays.ListAsync(sessionId, HttpContext.RequestAborted));
    }

    [HttpPost("sessions/{sessionId:int}/displays/{deviceId:int}/revoke")]
    [Authorize(Roles = "PlatformAdmin,Receptionist,Doctor")]
    public async Task<IActionResult> RevokeDisplay(int sessionId, int deviceId)
    {
        var (session, exists, allowed) = await ResolveSession(sessionId);
        if (!exists) return NotFound(new { error = "queue_not_found" });
        if (!allowed) return NotFound(new { error = "queue_not_found" });
        try { return Ok(await Displays.RevokeAsync(sessionId, deviceId, Audit, HttpContext.RequestAborted)); }
        catch (ApiException ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
    }

    [HttpGet("appointments/{appointmentId:int}")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> Mine(int appointmentId)
    {
        var uid = Uid;
        var entry = await db.QueueEntries.Include(x => x.SessionQueue)
            .ThenInclude(x => x.Entries).ThenInclude(x => x.Appointment)
            .Include(x => x.Appointment).ThenInclude(x => x.Patient)
            .SingleOrDefaultAsync(x => x.AppointmentId == appointmentId && x.Appointment.Patient.OwnerUserID == uid);
        if (entry is null) return NotFound(new { error = "queue_entry_not_found" });
        var entries = entry.SessionQueue.Entries;
        var current = entries.FirstOrDefault(x => x.Status == ClinicQueueStates.InConsultation)
            ?? entries.FirstOrDefault(x => x.Status == ClinicQueueStates.Called);
        var waiting = entries.Where(x => x.Status == ClinicQueueStates.Waiting)
            .OrderBy(x => x.Appointment.AppointmentTime).ThenBy(x => x.JoinedAtUtc).ThenBy(x => x.TicketNumber).ToList();
        var ownIndex = waiting.FindIndex(x => x.Id == entry.Id);
        var ahead = ownIndex < 0 ? 0 : ownIndex;
        var estimate = (await Estimates.ForSessionAsync(entry.DoctorId,
            entry.Appointment.ClinicID, entry.SessionQueue, entries, HttpContext.RequestAborted))[entry.Id];
        return Ok(new { appointmentId, entry.TicketNumber, entry.Status, queueStatus = entry.SessionQueue.Status,
            queueVersion = entry.SessionQueue.Version,
            currentTicketNumber = current?.TicketNumber, patientsAhead = ahead,
            waitEstimate = estimate,
            updatedAtUtc = new[] { entry.JoinedAtUtc, entry.CalledAtUtc, entry.ConsultationStartedAtUtc,
                entry.ConsultationCompletedAtUtc, entry.SkippedAtUtc, entry.LastRecalledAtUtc }.Max() });
    }
}

public sealed class DisplayPairingRequest
{
    public string? Label { get; set; }
    public string? RoomLabel { get; set; }
}
