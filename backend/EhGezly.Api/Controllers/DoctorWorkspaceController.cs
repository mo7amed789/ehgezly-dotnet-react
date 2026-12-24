using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>
/// Round 7A doctor-only clinical workspace. Access is granted only through an active
/// doctor record and an active doctor-clinic assignment for an encounter the doctor owns.
/// Client-supplied clinic/patient/doctor/appointment ids are never treated as authorization.
/// </summary>
[ApiController]
[Route("api/doctor-workspace")]
[Authorize(Roles = "Doctor")]
public sealed class DoctorWorkspaceController(AppDbContext db, TimeProvider clock, AuditService? audit = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private NoShowProtectionOptions Protection => NoShowProtection.OptionsFrom(HttpContext?.RequestServices);
    private AuditService Audit => audit ?? AuditService.ForHttp(db, HttpContext);
    private DateTime NowUtc => clock.GetUtcNow().UtcDateTime;
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? value) => value is null ? null : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc);

    private Task<int?> DoctorIdAsync() => db.Doctors.Where(d => d.UserID == Uid && d.IsActive)
        .Select(d => (int?)d.DoctorID).SingleOrDefaultAsync();

    private IQueryable<Appointment> OwnAppointments(int doctorId) => db.Appointments
        .Where(a => a.DoctorID == doctorId && a.DoctorClinic.IsActive && a.DoctorClinic.Doctor.IsActive &&
                    a.DoctorClinic.Clinic.IsActive && a.Patient.IsActive);

    private static object FollowUpDto(CareFollowUp f, DateTime now) => DoctorScope.FollowUpDto(f, now);

    private sealed record QueuePatientDto(int AppointmentId, int PatientId, int ClinicId, string PatientName,
        string ClinicName, int StartMinutes, int TicketNumber, string EntryStatus);

    private static QueuePatientDto QueuePatient(Appointment a, string clinicName, int ticketNumber, string entryStatus) =>
        new(a.AppointmentID, a.PatientID, a.ClinicID, a.Patient.FullName, clinicName,
            a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute, ticketNumber, entryStatus);

    private static bool IsBusyOrConcurrency(Exception ex) => DbErrors.IsTransientConflict(ex);

    [HttpGet("overview")]
    public async Task<IActionResult> Overview()
    {
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "workspace_not_found" });
        var today = CairoTime.Today;

        var appointmentRows = await OwnAppointments(doctorId.Value).Where(a => a.AppointmentDate == today)
            .Include(a => a.Patient).Include(a => a.DoctorClinic).ThenInclude(x => x.Clinic)
            .OrderBy(a => a.AppointmentTime).ToListAsync();

        // Safe queue projection for the doctor's own sessions today. Queue entries hold ticket
        // numbers and status only; clinical notes, case labels and follow-up plans stay out.
        var sessionRows = await db.DoctorSessions
            .Where(s => s.DoctorID == doctorId.Value && s.IsActive && s.SessionDate == today &&
                        s.DoctorClinic.IsActive && s.DoctorClinic.Doctor.IsActive &&
                        s.DoctorClinic.Clinic.IsActive)
            .Select(s => new { s.SessionID, s.ClinicID, clinicName = s.DoctorClinic.Clinic.Name })
            .ToListAsync();
        var sessionIds = sessionRows.Select(s => s.SessionID).ToList();
        var queueRows = sessionIds.Count == 0
            ? new List<(int QueueId, int SessionId)>()
            : (await db.SessionQueues.Where(q => sessionIds.Contains(q.DoctorSessionId))
                .Select(q => new { q.Id, q.DoctorSessionId }).ToListAsync())
                .Select(q => (QueueId: q.Id, SessionId: q.DoctorSessionId)).ToList();
        var queueIds = queueRows.Select(q => q.QueueId).ToList();
        var sessionByQueue = queueRows.ToDictionary(q => q.QueueId, q => q.SessionId);
        var entries = await db.QueueEntries.Where(e => queueIds.Contains(e.SessionQueueId))
            .OrderBy(e => e.TicketNumber)
            .Select(e => new { e.Id, e.SessionQueueId, e.AppointmentId, e.TicketNumber, e.Status, e.JoinedAtUtc })
            .ToListAsync();
        var appointmentById = appointmentRows.ToDictionary(a => a.AppointmentID);
        var clinicNameBySession = sessionRows.ToDictionary(s => s.SessionID, s => s.clinicName);
        var entryByAppointment = entries.GroupBy(e => e.AppointmentId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Id).First());
        string? EntryStatus(int appointmentId) =>
            entryByAppointment.TryGetValue(appointmentId, out var entry) ? entry.Status : null;

        var appointments = appointmentRows.Select(a => new
        {
            appointmentId = a.AppointmentID, patientId = a.PatientID, clinicId = a.ClinicID,
            patientName = a.Patient.FullName, clinicName = a.DoctorClinic.Clinic.Name,
            date = a.AppointmentDate.ToString("yyyy-MM-dd"),
            startMinutes = a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute,
            status = Lookup.StatusName(a.BookingStatusID), queueNumber = a.QueueNumber,
            queueEntryStatus = EntryStatus(a.AppointmentID)
        }).ToList();

        QueuePatientDto? current = null;
        var currentEntry = entries.FirstOrDefault(e => e.Status == ClinicQueueStates.InConsultation)
                           ?? entries.FirstOrDefault(e => e.Status == ClinicQueueStates.Called);
        if (currentEntry is not null && appointmentById.TryGetValue(currentEntry.AppointmentId, out var currentAppointment))
        {
            var clinicName = clinicNameBySession.GetValueOrDefault(
                sessionByQueue.GetValueOrDefault(currentEntry.SessionQueueId, -1), "");
            current = QueuePatient(currentAppointment, clinicName, currentEntry.TicketNumber, currentEntry.Status);
        }

        var waiting = entries.Where(e => e.Status == ClinicQueueStates.Waiting &&
                appointmentById.ContainsKey(e.AppointmentId))
            .OrderBy(e => appointmentById[e.AppointmentId].AppointmentTime)
            .ThenBy(e => e.JoinedAtUtc).ThenBy(e => e.TicketNumber).Take(10)
            .Select(e => QueuePatient(appointmentById[e.AppointmentId],
                clinicNameBySession.GetValueOrDefault(
                    sessionByQueue.GetValueOrDefault(e.SessionQueueId, -1), ""),
                e.TicketNumber, e.Status)).ToList();

        var followUpRows = await db.CareFollowUps.Where(f => f.DoctorId == doctorId &&
                f.Status != FollowUpStates.Completed && f.Status != FollowUpStates.Cancelled &&
                f.Clinic.IsActive && f.Patient.IsActive &&
                db.DoctorClinics.Any(dc => dc.DoctorID == f.DoctorId && dc.ClinicID == f.ClinicId &&
                    dc.IsActive && dc.Doctor.IsActive))
            .Include(f => f.Patient).OrderBy(f => f.DueAtUtc).Take(100).ToListAsync();

        var caseRows = await db.CareCases.Where(c => c.DoctorId == doctorId &&
                CareCaseStates.Active.Contains(c.Status) &&
                c.Clinic.IsActive && c.Patient.IsActive &&
                db.DoctorClinics.Any(dc => dc.DoctorID == c.DoctorId && dc.ClinicID == c.ClinicId &&
                    dc.IsActive && dc.Doctor.IsActive))
            .Include(c => c.Patient).OrderByDescending(c => c.UpdatedAtUtc).Take(100).ToListAsync();
        var cases = caseRows.Select(c => new
        {
            caseId = c.Id, patientId = c.PatientId, clinicId = c.ClinicId,
            patientName = c.Patient.FullName, label = c.Label, title = c.Label, status = c.Status,
            priority = c.Priority, updatedAtUtc = Utc(c.UpdatedAtUtc)
        }).ToList();

        var now = NowUtc;
        return Ok(new
        {
            doctorId = doctorId.Value,
            date = today.ToString("yyyy-MM-dd"),
            appointments,
            queue = new { current, next = waiting },
            followUps = followUpRows.Select(f => new { patientName = f.Patient.FullName, patientId = f.PatientId, item = FollowUpDto(f, now) }),
            cases
        });
    }

    [HttpGet("patients/{patientId:int}/timeline")]
    public async Task<IActionResult> Timeline(int patientId)
    {
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "patient_not_found" });
        // Chart read grant (B-11 revised): met the patient before, or a standing
        // Confirmed booking with this doctor today/later (pre-visit review).
        // Role, clinic membership, or a guessed patient id alone never grants access.
        var cairoToday = DateOnly.FromDateTime(CairoTime.FromUtc(NowUtc));
        var chartClinicIds = await DoctorScope.ChartClinicIdsAsync(db, doctorId.Value, patientId, cairoToday);
        if (chartClinicIds.Count == 0) return NotFound(new { error = "patient_not_found" });
        var encounterRows = await OwnAppointments(doctorId.Value)
            .Where(a => a.PatientID == patientId && chartClinicIds.Contains(a.ClinicID) &&
                        (DoctorScope.MetStatuses.Contains(a.BookingStatusID) ||
                         (a.BookingStatusID == Lookup.Confirmed && a.AppointmentDate >= cairoToday)))
            .Include(a => a.DoctorClinic).ThenInclude(dc => dc.Clinic)
            .OrderByDescending(a => a.AppointmentDate).ThenByDescending(a => a.AppointmentTime)
            .Take(100).ToListAsync();
        var encounters = encounterRows.Select(a => new
        {
            appointmentId = a.AppointmentID, clinicId = a.ClinicID, clinicName = a.DoctorClinic.Clinic.Name,
            date = a.AppointmentDate.ToString("yyyy-MM-dd"),
            startMinutes = a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute,
            status = Lookup.StatusName(a.BookingStatusID), reason = a.VisitReason
        }).ToList();

        var patient = await db.Patients.Where(p => p.PatientID == patientId && p.IsActive)
            .Select(p => new { id = p.PatientID, name = p.FullName, dateOfBirth = p.DateOfBirth, genderId = p.GenderID })
            .SingleOrDefaultAsync();
        if (patient is null) return NotFound(new { error = "patient_not_found" });

        // Notes, cases and follow-ups belong to the treating doctor only. Another doctor who
        // also saw this patient gets their own records, not this doctor's clinical content.
        var notes = await db.ClinicalNotes.Where(n => n.PatientId == patientId && n.DoctorId == doctorId &&
                chartClinicIds.Contains(n.ClinicId) &&
                n.Appointment.DoctorClinic.IsActive && n.Appointment.DoctorClinic.Doctor.IsActive &&
                n.Appointment.DoctorClinic.Clinic.IsActive)
            .Include(n => n.Addenda).OrderByDescending(n => n.CreatedAtUtc).Take(100).ToListAsync();
        var caseRows = await db.CareCases.Where(c => c.PatientId == patientId && c.DoctorId == doctorId &&
                chartClinicIds.Contains(c.ClinicId) &&
                c.Clinic.IsActive && c.Patient.IsActive &&
                db.DoctorClinics.Any(dc => dc.DoctorID == c.DoctorId && dc.ClinicID == c.ClinicId &&
                    dc.IsActive && dc.Doctor.IsActive))
            .OrderByDescending(c => c.UpdatedAtUtc).Take(100).ToListAsync();
        var followUpRows = await db.CareFollowUps.Where(f => f.PatientId == patientId && f.DoctorId == doctorId &&
                chartClinicIds.Contains(f.ClinicId) &&
                f.Clinic.IsActive && f.Patient.IsActive &&
                db.DoctorClinics.Any(dc => dc.DoctorID == f.DoctorId && dc.ClinicID == f.ClinicId &&
                    dc.IsActive && dc.Doctor.IsActive))
            .OrderByDescending(f => f.DueAtUtc).Take(100).ToListAsync();

        var now = NowUtc;
        Audit.Record(AuditActions.ClinicalChartViewed, "PatientChart", patientId.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctorId, ["patientId"] = patientId,
                ["clinicId"] = chartClinicIds.Count == 1 ? chartClinicIds[0] : 0,
                ["count"] = chartClinicIds.Count
            });
        await db.SaveChangesAsync();

        return Ok(new
        {
            doctorId = doctorId.Value,
            patient,
            encounters,
            cases = caseRows.Select(c => new
            {
                caseId = c.Id, c.ClinicId, label = c.Label, title = c.Label, status = c.Status,
                priority = c.Priority, summary = c.Summary, ongoingPlan = c.OngoingPlan, version = c.Version,
                createdAtUtc = Utc(c.CreatedAtUtc), updatedAtUtc = Utc(c.UpdatedAtUtc), closedAtUtc = Utc(c.ClosedAtUtc),
                closedOutcome = c.ClosedOutcome, reopenCount = c.ReopenCount, lastReopenedAtUtc = Utc(c.LastReopenedAtUtc)
            }),
            notes = notes.Select(n => new
            {
                noteId = n.Id, n.AppointmentId, n.CareCaseId, n.ClinicId, body = n.Body, status = n.Status,
                version = n.Version, authorUserId = n.AuthorUserId, createdAtUtc = Utc(n.CreatedAtUtc),
                updatedAtUtc = Utc(n.UpdatedAtUtc), finalizedAtUtc = Utc(n.FinalizedAtUtc),
                addenda = n.Addenda.OrderBy(a => a.CreatedAtUtc).Select(a => new
                {
                    addendumId = a.Id, body = a.Body, authorUserId = a.AuthorUserId,
                    createdAtUtc = Utc(a.CreatedAtUtc)
                })
            }),
            followUps = followUpRows.Select(f => FollowUpDto(f, now))
        });
    }

    [HttpPut("appointments/{appointmentId:int}/note")]
    public async Task<IActionResult> SaveDraft(int appointmentId, ClinicalNoteDraftRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Body) || request.Body.Length > 20000)
            return BadRequest(new { error = "note_body_invalid" });
        var doctorId = await DoctorIdAsync();
        var appointment = doctorId is null ? null : await OwnAppointments(doctorId.Value)
            .FirstOrDefaultAsync(a => a.AppointmentID == appointmentId);
        if (appointment is null) return NotFound(new { error = "encounter_not_found" });
        if (!DoctorScope.EncounterWritable(appointment))
            return Conflict(new { error = "encounter_not_writable" });

        CareCase? careCase = null;
        if (request.CaseId is int caseId)
        {
            careCase = await db.CareCases.SingleOrDefaultAsync(c => c.Id == caseId &&
                c.PatientId == appointment.PatientID && c.ClinicId == appointment.ClinicID &&
                c.DoctorId == appointment.DoctorID && CareCaseStates.Active.Contains(c.Status));
            if (careCase is null) return NotFound(new { error = "case_not_found" });
        }

        var now = NowUtc;
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            var note = await db.ClinicalNotes.SingleOrDefaultAsync(n => n.AppointmentId == appointmentId);
            if (note is null)
            {
                if (request.Version.GetValueOrDefault() != 0)
                    return Conflict(new { error = "note_version_conflict" });
                note = new ClinicalNote
                {
                    AppointmentId = appointmentId, PatientId = appointment.PatientID,
                    ClinicId = appointment.ClinicID, DoctorId = appointment.DoctorID,
                    CareCaseId = careCase?.Id, AuthorUserId = Uid, Body = request.Body,
                    Status = ClinicalNoteStates.Draft, Version = 1,
                    CreatedAtUtc = now, UpdatedAtUtc = now
                };
                db.ClinicalNotes.Add(note);
                await db.SaveChangesAsync();
                Audit.Record(AuditActions.ClinicalNoteCreated, "ClinicalNote", note.Id.ToString(), AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["clinicalNoteId"] = note.Id, ["version"] = note.Version,
                        ["appointmentId"] = appointmentId, ["clinicId"] = appointment.ClinicID
                    });
            }
            else
            {
                if (note.DoctorId != doctorId || note.PatientId != appointment.PatientID ||
                    note.ClinicId != appointment.ClinicID)
                    return NotFound(new { error = "encounter_not_found" });
                if (note.Status != ClinicalNoteStates.Draft)
                    return Conflict(new { error = "note_finalized_use_addendum" });
                if (request.Version is null || request.Version.Value != note.Version)
                    return Conflict(new { error = "note_version_conflict" });
                if (request.CaseId != note.CareCaseId)
                    return Conflict(new { error = "note_case_immutable" });
                db.Entry(note).Property(n => n.Version).OriginalValue = request.Version.Value;
                note.Body = request.Body;
                note.Version++;
                note.UpdatedAtUtc = now;
                await db.SaveChangesAsync();
                Audit.Record(AuditActions.ClinicalNoteUpdated, "ClinicalNote", note.Id.ToString(), AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["clinicalNoteId"] = note.Id, ["version"] = note.Version,
                        ["appointmentId"] = appointmentId, ["clinicId"] = appointment.ClinicID
                    });
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new
            {
                noteId = note.Id, appointmentId, body = note.Body, status = note.Status,
                version = note.Version, updatedAtUtc = Utc(note.UpdatedAtUtc)
            });
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "note_version_conflict" });
        }
    }

    [HttpPost("appointments/{appointmentId:int}/note/finalize")]
    public async Task<IActionResult> FinalizeNote(int appointmentId, VersionRequest request)
    {
        var doctorId = await DoctorIdAsync();
        var note = doctorId is null ? null : await db.ClinicalNotes
            .SingleOrDefaultAsync(n => n.AppointmentId == appointmentId && n.DoctorId == doctorId);
        if (note is null) return NotFound(new { error = "note_not_found" });
        var appointment = await OwnAppointments(doctorId!.Value).FirstOrDefaultAsync(a => a.AppointmentID == appointmentId);
        if (appointment is null) return NotFound(new { error = "note_not_found" });
        if (!DoctorScope.EncounterWritable(appointment))
            return Conflict(new { error = "encounter_not_writable" });
        if (note.Status != ClinicalNoteStates.Draft) return Conflict(new { error = "note_already_finalized" });
        if (request.Version != note.Version) return Conflict(new { error = "note_version_conflict" });

        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            var now = NowUtc;
            db.Entry(note).Property(n => n.Version).OriginalValue = request.Version;
            note.Status = ClinicalNoteStates.Finalized;
            note.FinalizedAtUtc = now;
            note.UpdatedAtUtc = now;
            note.Version++;
            Audit.Record(AuditActions.ClinicalNoteFinalized, "ClinicalNote", note.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["clinicalNoteId"] = note.Id, ["version"] = note.Version,
                    ["appointmentId"] = appointmentId, ["clinicId"] = appointment.ClinicID
                });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new
            {
                noteId = note.Id, status = note.Status, version = note.Version,
                finalizedAtUtc = Utc(note.FinalizedAtUtc)
            });
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "note_version_conflict" });
        }
    }

    [HttpPost("appointments/{appointmentId:int}/note/addenda")]
    public async Task<IActionResult> Addendum(int appointmentId, ClinicalNoteAddendumRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Body) || request.Body.Length > 20000)
            return BadRequest(new { error = "addendum_body_invalid" });
        var doctorId = await DoctorIdAsync();
        var note = doctorId is null ? null : await db.ClinicalNotes
            .SingleOrDefaultAsync(n => n.AppointmentId == appointmentId && n.DoctorId == doctorId);
        if (note is null) return NotFound(new { error = "note_not_found" });
        var appointment = await OwnAppointments(doctorId!.Value).FirstOrDefaultAsync(a => a.AppointmentID == appointmentId);
        if (appointment is null) return NotFound(new { error = "note_not_found" });
        if (!DoctorScope.EncounterWritable(appointment))
            return Conflict(new { error = "encounter_not_writable" });
        if (note.Status != ClinicalNoteStates.Finalized) return Conflict(new { error = "finalize_note_first" });

        var now = NowUtc;
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            var addendum = new ClinicalNoteAddendum
            {
                ClinicalNoteId = note.Id, AuthorUserId = Uid, Body = request.Body, CreatedAtUtc = now
            };
            db.ClinicalNoteAddenda.Add(addendum);
            await db.SaveChangesAsync();
            Audit.Record(AuditActions.ClinicalNoteAddendumAdded, "ClinicalNote", note.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["clinicalNoteId"] = note.Id, ["addendumId"] = addendum.Id,
                    ["appointmentId"] = appointmentId, ["clinicId"] = appointment.ClinicID
                });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new
            {
                addendumId = addendum.Id, noteId = note.Id, addendum.Body,
                createdAtUtc = Utc(addendum.CreatedAtUtc)
            });
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "note_version_conflict" });
        }
    }

    [HttpPost("cases")]
    public async Task<IActionResult> CreateCase(CareCaseCreateRequest request)
    {
        var label = request.Label?.Trim();
        if (string.IsNullOrWhiteSpace(label) || label.Length > 120) return BadRequest(new { error = "case_label_invalid" });
        var priority = string.IsNullOrWhiteSpace(request.Priority) ? CareCasePriorities.Routine : request.Priority.Trim();
        if (!CareCasePriorities.All.Contains(priority, StringComparer.Ordinal))
            return BadRequest(new { error = "case_priority_invalid" });
        var summary = request.Summary?.Trim() ?? "";
        var ongoingPlan = request.OngoingPlan?.Trim() ?? "";
        if (summary.Length > 4000 || ongoingPlan.Length > 4000)
            return BadRequest(new { error = "case_text_too_long" });
        var doctorId = await DoctorIdAsync();
        var appointment = doctorId is null ? null : await OwnAppointments(doctorId.Value)
            .FirstOrDefaultAsync(a => a.AppointmentID == request.AppointmentId);
        if (appointment is null) return NotFound(new { error = "encounter_not_found" });
        if (!DoctorScope.EncounterWritable(appointment))
            return Conflict(new { error = "encounter_not_writable" });
        var now = NowUtc;
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            var careCase = new CareCase
            {
                PatientId = appointment.PatientID, ClinicId = appointment.ClinicID,
                DoctorId = appointment.DoctorID, CreatedByUserId = Uid, Label = label,
                SourceAppointmentId = appointment.AppointmentID, Priority = priority,
                Summary = summary, OngoingPlan = ongoingPlan, Status = CareCaseStates.Open, Version = 1,
                CreatedAtUtc = now, UpdatedAtUtc = now
            };
            db.CareCases.Add(careCase);
            await db.SaveChangesAsync();
            db.CareCaseEncounterLinks.Add(new CareCaseEncounterLink
            {
                CareCaseId = careCase.Id, AppointmentId = appointment.AppointmentID,
                LinkedByUserId = Uid, LinkedAtUtc = now
            });
            db.CareCaseHistories.Add(new CareCaseHistory
            {
                CareCaseId = careCase.Id, EventType = "Created", ToStatus = careCase.Status,
                ToPriority = careCase.Priority, ActorUserId = Uid, CreatedAtUtc = now
            });
            Audit.Record(AuditActions.CareCaseCreated, "CareCase", careCase.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["careCaseId"] = careCase.Id, ["appointmentId"] = appointment.AppointmentID,
                    ["clinicId"] = careCase.ClinicId, ["newStatus"] = careCase.Status,
                    ["newPriority"] = careCase.Priority, ["version"] = careCase.Version
                });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new
            {
                caseId = careCase.Id, careCase.PatientId, careCase.ClinicId, careCase.Label,
                title = careCase.Label, careCase.Priority, careCase.Summary, careCase.OngoingPlan,
                careCase.Status, careCase.Version, sourceAppointmentId = careCase.SourceAppointmentId,
                createdAtUtc = Utc(careCase.CreatedAtUtc)
            });
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "case_concurrency_conflict" });
        }
    }

    [HttpPost("follow-ups")]
    public async Task<IActionResult> CreateFollowUp(CareFollowUpCreateRequest request)
    {
        var plan = request.Plan?.Trim();
        if (request.DueAtUtc.Offset != TimeSpan.Zero || request.DueAtUtc <= clock.GetUtcNow() ||
            request.DueAtUtc > clock.GetUtcNow().AddYears(2) ||
            string.IsNullOrWhiteSpace(plan) || plan.Length > 1000)
            return BadRequest(new { error = "follow_up_invalid" });
        var doctorId = await DoctorIdAsync();
        var appointment = doctorId is null ? null : await OwnAppointments(doctorId.Value)
            .FirstOrDefaultAsync(a => a.AppointmentID == request.AppointmentId);
        if (appointment is null) return NotFound(new { error = "encounter_not_found" });
        if (!DoctorScope.EncounterWritable(appointment))
            return Conflict(new { error = "encounter_not_writable" });
        CareCase? careCase = null;
        if (request.CaseId is int caseId)
        {
            careCase = await db.CareCases.SingleOrDefaultAsync(c => c.Id == caseId &&
                c.PatientId == appointment.PatientID && c.ClinicId == appointment.ClinicID &&
                c.DoctorId == appointment.DoctorID && CareCaseStates.Active.Contains(c.Status));
            if (careCase is null) return NotFound(new { error = "case_not_found" });
        }
        var now = NowUtc;
        var followUp = new CareFollowUp
        {
            CareCaseId = careCase?.Id, PatientId = appointment.PatientID, ClinicId = appointment.ClinicID,
            DoctorId = appointment.DoctorID, SourceAppointmentId = appointment.AppointmentID,
            DueAtUtc = request.DueAtUtc.UtcDateTime, RecommendedDueAtUtc = request.DueAtUtc.UtcDateTime,
            Plan = plan!, Status = FollowUpStates.NeedsScheduling,
            CreatedByUserId = Uid, CreatedAtUtc = now, UpdatedAtUtc = now
        };
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            db.CareFollowUps.Add(followUp);
            await db.SaveChangesAsync();
            db.CareFollowUpEvents.Add(new CareFollowUpEvent
            {
                CareFollowUpId = followUp.Id, EventType = "Created", ToStatus = followUp.Status,
                ActorUserId = Uid, CreatedAtUtc = now
            });
            Audit.Record(AuditActions.FollowUpCreated, "CareFollowUp", followUp.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["followUpId"] = followUp.Id, ["appointmentId"] = appointment.AppointmentID,
                    ["clinicId"] = followUp.ClinicId, ["newStatus"] = followUp.Status
                });
            await db.SaveChangesAsync();
            if (request.BookNow is not null)
            {
                await FollowUpBooking.BookInTransactionAsync(db, clock, Audit, followUp,
                    request.BookNow.SessionId, request.BookNow.StartMinutes, Uid, noShowOptions: Protection);
            }
            await tx.CommitAsync();
            return Ok(FollowUpDto(followUp, now));
        }
        catch (ApiException ex)
        {
            await tx.RollbackAsync();
            return StatusCode(ex.Status, new { error = ex.Message });
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "follow_up_concurrency_conflict" });
        }
    }

    [HttpPut("follow-ups/{followUpId:int}/status")]
    public async Task<IActionResult> ChangeFollowUp(int followUpId, FollowUpStatusRequest request)
    {
        if (!FollowUpStates.All.Contains(request.Status, StringComparer.Ordinal))
            return BadRequest(new { error = "follow_up_status_invalid" });
        var doctorId = await DoctorIdAsync();
        var followUp = doctorId is null ? null : await db.CareFollowUps.SingleOrDefaultAsync(f =>
            f.Id == followUpId && f.DoctorId == doctorId && f.Clinic.IsActive && f.Patient.IsActive &&
            db.DoctorClinics.Any(dc => dc.DoctorID == f.DoctorId && dc.ClinicID == f.ClinicId &&
                dc.IsActive && dc.Doctor.IsActive));
        if (followUp is null) return NotFound(new { error = "follow_up_not_found" });
        // A recommendation cannot be labelled scheduled without an appointment created through
        // the normal transactional booking path. Completion follows the booked encounter.
        if (request.Status == FollowUpStates.Scheduled)
            return Conflict(new { error = "book_through_available_session" });
        if (followUp.Status is FollowUpStates.Completed or FollowUpStates.Cancelled)
            return Conflict(new { error = "follow_up_terminal" });
        if (followUp.BookedAppointmentId is not null && request.Status == FollowUpStates.Cancelled)
            return Conflict(new { error = "cancel_booked_appointment_first" });
        if (request.Status is FollowUpStates.NeedsRescheduling or FollowUpStates.MissedAppointment)
            return Conflict(new { error = "follow_up_transition_invalid" });
        if (request.Status == FollowUpStates.NeedsScheduling && followUp.Status != FollowUpStates.NeedsScheduling)
            return Conflict(new { error = "follow_up_transition_invalid" });
        if (request.Status == FollowUpStates.Completed && followUp.BookedAppointmentId is null)
            return Conflict(new { error = "complete_booked_appointment_only" });
        if (followUp.BookedAppointmentId is not null && request.Status == FollowUpStates.Completed)
        {
            var appointmentStatus = await db.Appointments.Where(a => a.AppointmentID == followUp.BookedAppointmentId)
                .Select(a => (int?)a.BookingStatusID).SingleOrDefaultAsync();
            if (appointmentStatus != Lookup.Completed) return Conflict(new { error = "complete_appointment_first" });
        }
        if (followUp.Status == FollowUpStates.Scheduled && request.Status == FollowUpStates.Cancelled)
            return Conflict(new { error = "cancel_booked_appointment_first" });
        if (followUp.Status == request.Status)
            return Conflict(new { error = "follow_up_no_change" });
        var previousStatus = followUp.Status;
        var now = NowUtc;
        db.Entry(followUp).Property(f => f.Version).OriginalValue = followUp.Version;
        followUp.Version++;
        followUp.Status = request.Status;
        followUp.UpdatedAtUtc = now;
        db.CareFollowUpEvents.Add(new CareFollowUpEvent
        {
            CareFollowUpId = followUp.Id, EventType = "StatusChanged", FromStatus = previousStatus,
            ToStatus = request.Status, AppointmentId = followUp.BookedAppointmentId,
            ActorUserId = Uid, CreatedAtUtc = now
        });
        Audit.Record(AuditActions.FollowUpChanged, "CareFollowUp", followUp.Id.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["followUpId"] = followUp.Id, ["clinicId"] = followUp.ClinicId,
                ["previousStatus"] = previousStatus, ["newStatus"] = request.Status
            });
        try { await db.SaveChangesAsync(); }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            db.ChangeTracker.Clear();
            return Conflict(new { error = "follow_up_concurrency_conflict" });
        }
        return Ok(FollowUpDto(followUp, now));
    }

    [HttpPost("cases/{caseId:int}/close")]
    public async Task<IActionResult> CloseCase(int caseId,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)]
        CareCaseCloseRequest? request = null)
    {
        var outcome = request?.Outcome?.Trim();
        if (request is not null && (string.IsNullOrWhiteSpace(outcome) || outcome.Length > 2000))
            return BadRequest(new { error = "case_outcome_required" });
        var doctorId = await DoctorIdAsync();
        var careCase = doctorId is null ? null : await db.CareCases.SingleOrDefaultAsync(c =>
            c.Id == caseId && c.DoctorId == doctorId && c.Clinic.IsActive && c.Patient.IsActive &&
            db.DoctorClinics.Any(dc => dc.DoctorID == c.DoctorId && dc.ClinicID == c.ClinicId &&
                dc.IsActive && dc.Doctor.IsActive));
        if (careCase is null) return NotFound(new { error = "case_not_found" });
        if (careCase.Status == CareCaseStates.Closed) return Conflict(new { error = "case_already_closed" });
        // B-40: Version is mandatory; active follow-ups/milestones block closing.
        if (request?.Version is not long expected)
            return BadRequest(new { error = "case_version_required" });
        if (expected != careCase.Version)
            return Conflict(new { error = "case_version_conflict" });
        var hasActiveWork =
            await db.CareFollowUps.AnyAsync(f => f.CareCaseId == caseId &&
                FollowUpStates.Active.Contains(f.Status)) ||
            await db.CareCaseMilestones.AnyAsync(m => m.CareCaseId == caseId &&
                m.Status == MilestoneStates.Pending);
        if (hasActiveWork) return Conflict(new { error = "case_has_active_work" });
        var now = NowUtc;
        var previousStatus = careCase.Status;
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            if (request?.Version is long version)
                db.Entry(careCase).Property(c => c.Version).OriginalValue = version;
            careCase.Status = CareCaseStates.Closed;
            careCase.ClosedAtUtc = careCase.UpdatedAtUtc = now;
            careCase.ClosedOutcome = outcome;
            careCase.Version++;
            db.CareCaseHistories.Add(new CareCaseHistory
            {
                CareCaseId = careCase.Id, EventType = "Closed", FromStatus = previousStatus,
                ToStatus = careCase.Status, Outcome = outcome, ActorUserId = Uid, CreatedAtUtc = now
            });
            Audit.Record(AuditActions.CareCaseClosed, "CareCase", careCase.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["careCaseId"] = careCase.Id, ["clinicId"] = careCase.ClinicId,
                    ["previousStatus"] = previousStatus, ["newStatus"] = careCase.Status,
                    ["version"] = careCase.Version
                });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new
            {
                caseId = careCase.Id, status = careCase.Status, closedAtUtc = Utc(careCase.ClosedAtUtc),
                closedOutcome = careCase.ClosedOutcome, version = careCase.Version
            });
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "case_version_conflict" });
        }
    }
}

public sealed record ClinicalNoteDraftRequest(string Body, long? Version, int? CaseId = null);
public sealed record VersionRequest(long Version);
public sealed record ClinicalNoteAddendumRequest(string Body);
public sealed record CareCaseCreateRequest(int AppointmentId, string? Label, string? Priority = null,
    string? Summary = null, string? OngoingPlan = null);
public sealed record CareCaseCloseRequest(long? Version, string? Outcome);
public sealed record FollowUpBookNowRequest(int SessionId, int StartMinutes);
public sealed record CareFollowUpCreateRequest(int AppointmentId, int? CaseId, DateTimeOffset DueAtUtc, string Plan,
    FollowUpBookNowRequest? BookNow = null);
public sealed record FollowUpStatusRequest(string Status);
