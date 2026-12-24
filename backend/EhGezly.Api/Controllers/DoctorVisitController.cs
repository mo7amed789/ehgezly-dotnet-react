using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>
/// Round 7B doctor pre-visit brief, follow-up presets/slot preview/fulfillment and the
/// atomic visit wrap-up flow. Doctor-only; all ids are resolved through the active doctor
/// record and active assignment, returning safe 404s for out-of-scope records.
/// </summary>
[ApiController]
[Route("api/doctor-workspace")]
[Authorize(Roles = "Doctor")]
public sealed class DoctorVisitController(AppDbContext db, TimeProvider clock, AuditService? audit = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private NoShowProtectionOptions Protection => NoShowProtection.OptionsFrom(HttpContext?.RequestServices);
    private AuditService Audit => audit ?? AuditService.ForHttp(db, HttpContext);
    private DateTime NowUtc => clock.GetUtcNow().UtcDateTime;
    private Task<int?> DoctorIdAsync() => DoctorScope.DoctorIdAsync(db, Uid);
    private static bool IsBusyOrConcurrency(Exception ex) => DbErrors.IsTransientConflict(ex);
    private static DateTimeOffset UtcOffset(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    [HttpGet("patients/{patientId:int}/brief")]
    public async Task<IActionResult> Brief(int patientId)
    {
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "patient_not_found" });
        // B-11 (revised): pre-visit brief is read-only; grant = met before or a
        // standing Confirmed booking with this doctor today/later. Content stays
        // limited to this doctor's own records at the granted clinics.
        var cairoToday = DateOnly.FromDateTime(CairoTime.FromUtc(NowUtc));
        var chartClinicIds = await DoctorScope.ChartClinicIdsAsync(db, doctorId.Value, patientId, cairoToday);
        if (chartClinicIds.Count == 0) return NotFound(new { error = "patient_not_found" });
        var patient = await db.Patients.Where(p => p.PatientID == patientId && p.IsActive)
            .Select(p => new { id = p.PatientID, name = p.FullName }).SingleOrDefaultAsync();
        if (patient is null) return NotFound(new { error = "patient_not_found" });

        var now = NowUtc;
        var today = DateOnly.FromDateTime(CairoTime.FromUtc(now));
        var cases = await DoctorScope.OwnCases(db, doctorId.Value)
            .Where(c => c.PatientId == patientId && chartClinicIds.Contains(c.ClinicId)).Include(c => c.Clinic)
            .OrderByDescending(c => c.UpdatedAtUtc).Take(100).ToListAsync();
        var activeCases = cases.Where(c => CareCaseStates.Active.Contains(c.Status, StringComparer.Ordinal)).ToList();
        var activeCaseIds = activeCases.Select(c => c.Id).ToList();
        var milestones = await db.CareCaseMilestones
            .Where(m => activeCaseIds.Contains(m.CareCaseId) && m.Status == MilestoneStates.Pending)
            .OrderBy(m => m.TargetDate).ThenBy(m => m.Id).Take(200).ToListAsync();
        var followUps = await DoctorScope.OwnFollowUps(db, doctorId.Value)
            .Where(f => f.PatientId == patientId && chartClinicIds.Contains(f.ClinicId) &&
                (f.Status == FollowUpStates.NeedsScheduling || f.Status == FollowUpStates.NeedsRescheduling ||
                 f.Status == FollowUpStates.MissedAppointment || f.Status == FollowUpStates.Scheduled))
            .OrderBy(f => f.DueAtUtc).Take(100).ToListAsync();
        var lastNote = await db.ClinicalNotes
            .Where(n => n.PatientId == patientId && n.DoctorId == doctorId && chartClinicIds.Contains(n.ClinicId) &&
                n.Status == ClinicalNoteStates.Finalized && n.Appointment.DoctorClinic.IsActive &&
                n.Appointment.DoctorClinic.Doctor.IsActive && n.Appointment.DoctorClinic.Clinic.IsActive)
            .OrderByDescending(n => n.FinalizedAtUtc).ThenByDescending(n => n.Id)
            .Select(n => new { n.Id, n.AppointmentId, n.FinalizedAtUtc, n.Body }).FirstOrDefaultAsync();
        var dueSoonCutoff = now.AddDays(7);
        var caseTitles = activeCases.ToDictionary(c => c.Id, c => c.Label);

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
            patient,
            generatedAtUtc = DoctorScope.Utc(now),
            activeCases = activeCases.Select(c => new
            {
                caseId = c.Id, title = c.Label, label = c.Label, clinicId = c.ClinicId, clinicName = c.Clinic.Name,
                status = c.Status, priority = c.Priority, summary = c.Summary, ongoingPlan = c.OngoingPlan,
                version = c.Version, updatedAtUtc = DoctorScope.Utc(c.UpdatedAtUtc),
                pendingMilestoneCount = milestones.Count(m => m.CareCaseId == c.Id)
            }).ToList(),
            pendingMilestones = milestones.Select(m => new
            {
                milestoneId = m.Id, caseId = m.CareCaseId, caseTitle = caseTitles.GetValueOrDefault(m.CareCaseId),
                title = m.Title, description = m.Description, targetDate = DoctorScope.Day(m.TargetDate),
                status = m.Status, linkedAppointmentId = m.LinkedAppointmentId,
                isOverdue = m.TargetDate < today
            }).ToList(),
            followUps = followUps.Select(f => new
            {
                id = f.Id, caseId = f.CareCaseId, caseTitle = f.CareCaseId is int cid ? caseTitles.GetValueOrDefault(cid) : null,
                patientId = f.PatientId, doctorId = f.DoctorId, clinicId = f.ClinicId,
                sourceAppointmentId = f.SourceAppointmentId, bookedAppointmentId = f.BookedAppointmentId,
                lastMissedAppointmentId = f.LastMissedAppointmentId, lastMissedAtUtc = DoctorScope.Utc(f.LastMissedAtUtc),
                lastMissedKind = f.LastMissedKind, dueAtUtc = DoctorScope.Utc(f.DueAtUtc), plan = f.Plan,
                status = f.Status, isMissed = f.Status is FollowUpStates.NeedsRescheduling or FollowUpStates.MissedAppointment,
                isOverdue = f.DueAtUtc < now, isDueSoon = f.DueAtUtc >= now && f.DueAtUtc <= dueSoonCutoff,
                createdAtUtc = DoctorScope.Utc(f.CreatedAtUtc), updatedAtUtc = DoctorScope.Utc(f.UpdatedAtUtc)
            }).ToList(),
            lastFinalizedNote = lastNote is null ? null : new
            {
                noteId = lastNote.Id, appointmentId = lastNote.AppointmentId,
                finalizedAtUtc = DoctorScope.Utc(lastNote.FinalizedAtUtc),
                preview = lastNote.Body.Length <= 200 ? lastNote.Body : lastNote.Body[..200]
            }
        });
    }

    [HttpGet("follow-ups/presets")]
    public async Task<IActionResult> Presets()
    {
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "workspace_not_found" });
        var localNow = CairoTime.FromUtc(NowUtc);
        var baseDate = DateOnly.FromDateTime(localNow);
        (string Key, DateOnly Date)[] defs =
        {
            ("plus3d", baseDate.AddDays(3)),
            ("plus1w", baseDate.AddDays(7)),
            ("plus2w", baseDate.AddDays(14)),
            ("plus1m", baseDate.AddMonths(1)),
            ("plus3m", baseDate.AddMonths(3))
        };
        return Ok(new
        {
            generatedAtUtc = DoctorScope.Utc(NowUtc),
            timezone = "Africa/Cairo",
            presets = defs.Select(d => new
            {
                key = d.Key, date = DoctorScope.Day(d.Date),
                // Due at end of the Cairo day so it is not overdue all due-day.
                dueAtUtc = UtcOffset(CairoTime.ToUtc(d.Date, new TimeOnly(23, 59, 59)))
            }).ToList()
        });
    }

    [HttpGet("follow-ups/{followUpId:int}/slots")]
    public async Task<IActionResult> Slots(int followUpId, int days = 14)
    {
        if (days is < 1 or > 31) return BadRequest(new { error = "days_invalid" });
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "follow_up_not_found" });
        var followUp = await DoctorScope.OwnFollowUps(db, doctorId.Value).SingleOrDefaultAsync(f => f.Id == followUpId);
        if (followUp is null) return NotFound(new { error = "follow_up_not_found" });
        if (!FollowUpStates.Schedulable.Contains(followUp.Status, StringComparer.Ordinal) ||
            followUp.BookedAppointmentId is not null)
            return Conflict(new { error = "follow_up_not_schedulable" });
        var slots = await FollowUpBooking.AvailableSlotsAsync(db, clock, followUp, days);
        return Ok(new
        {
            followUpId = followUp.Id, doctorId = followUp.DoctorId, clinicId = followUp.ClinicId,
            recommendedAtUtc = DoctorScope.Utc(followUp.RecommendedDueAtUtc ?? followUp.DueAtUtc),
            slots = slots.Select(s => new
            {
                sessionId = s.SessionId, date = DoctorScope.Day(s.Date), startMinutes = s.StartMinutes,
                durationMinutes = s.DurationMinutes
            }).ToList()
        });
    }

    [HttpPost("follow-ups/{followUpId:int}/fulfill")]
    public async Task<IActionResult> Fulfill(int followUpId,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)]
        FollowUpFulfillRequest? request = null)
    {
        var nowCheck = NowUtc;
        var wantsNext = request?.NextDueAtUtc is not null || !string.IsNullOrWhiteSpace(request?.NextPlan);
        var nextDueUtc = default(DateTime);
        var nextPlan = request?.NextPlan?.Trim();
        if (wantsNext)
        {
            if (request!.NextDueAtUtc is null || string.IsNullOrWhiteSpace(nextPlan) ||
                request.NextDueAtUtc.Value.Offset != TimeSpan.Zero || request.NextDueAtUtc.Value <= UtcOffset(nowCheck) ||
                request.NextDueAtUtc.Value > UtcOffset(nowCheck.AddYears(2)) ||
                nextPlan.Length > 1000)
                return BadRequest(new { error = "follow_up_invalid" });
            nextDueUtc = request.NextDueAtUtc.Value.UtcDateTime;
        }
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "follow_up_not_found" });
        var followUp = await DoctorScope.OwnFollowUps(db, doctorId.Value).SingleOrDefaultAsync(f => f.Id == followUpId);
        if (followUp is null) return NotFound(new { error = "follow_up_not_found" });
        if (followUp.Status is FollowUpStates.Completed or FollowUpStates.Cancelled)
            return Conflict(new { error = "follow_up_terminal" });
        if (followUp.BookedAppointmentId is null)
            return Conflict(new { error = "complete_booked_appointment_only" });
        var bookedId = followUp.BookedAppointmentId.Value;
        var appointmentStatus = await db.Appointments.Where(a => a.AppointmentID == bookedId)
            .Select(a => (int?)a.BookingStatusID).SingleOrDefaultAsync();
        if (appointmentStatus != Lookup.Completed) return Conflict(new { error = "complete_appointment_first" });

        var now = NowUtc;
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            // B-40: re-read inside the transaction; stale pre-reads decide nothing.
            db.ChangeTracker.Clear();
            followUp = await DoctorScope.OwnFollowUps(db, doctorId.Value)
                .SingleOrDefaultAsync(f => f.Id == followUpId);
            if (followUp is null) throw new ApiException(404, "follow_up_not_found");
            if (followUp.Status is FollowUpStates.Completed or FollowUpStates.Cancelled)
                throw new ApiException(409, "follow_up_terminal");
            if (followUp.BookedAppointmentId != bookedId)
                throw new ApiException(409, "follow_up_changed");
            var booked = await DoctorScope.OwnAppointments(db, doctorId.Value)
                .Where(a => a.AppointmentID == bookedId)
                .Select(a => new { a.BookingStatusID, a.PatientID, a.ClinicID, a.DoctorID })
                .SingleOrDefaultAsync();
            if (booked is null || booked.PatientID != followUp.PatientId ||
                booked.ClinicID != followUp.ClinicId || booked.DoctorID != followUp.DoctorId)
                throw new ApiException(404, "follow_up_not_found");
            if (booked.BookingStatusID != Lookup.Completed)
                throw new ApiException(409, "complete_appointment_first");
            var previous = followUp.Status;
            db.Entry(followUp).Property(f => f.Version).OriginalValue = followUp.Version;
            followUp.Version++;
            followUp.Status = FollowUpStates.Completed;
            followUp.UpdatedAtUtc = now;
            db.CareFollowUpEvents.Add(new CareFollowUpEvent
            {
                CareFollowUpId = followUp.Id, EventType = "Fulfilled", FromStatus = previous,
                ToStatus = FollowUpStates.Completed, AppointmentId = bookedId, ActorUserId = Uid, CreatedAtUtc = now
            });
            Audit.Record(AuditActions.FollowUpFulfilled, "CareFollowUp", followUp.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["followUpId"] = followUp.Id, ["appointmentId"] = bookedId, ["clinicId"] = followUp.ClinicId,
                    ["previousStatus"] = previous, ["newStatus"] = FollowUpStates.Completed
                });
            await db.SaveChangesAsync();

            CareFollowUp? next = null;
            if (wantsNext)
            {
                // Next follow-up inherits the case only while it is still active.
                var inheritCaseId = followUp.CareCaseId is int cid &&
                    await db.CareCases.AnyAsync(c => c.Id == cid && CareCaseStates.Active.Contains(c.Status))
                    ? followUp.CareCaseId : null;
                next = new CareFollowUp
                {
                    CareCaseId = inheritCaseId, PatientId = followUp.PatientId, ClinicId = followUp.ClinicId,
                    DoctorId = followUp.DoctorId, SourceAppointmentId = bookedId, DueAtUtc = nextDueUtc,
                    RecommendedDueAtUtc = nextDueUtc,
                    Plan = nextPlan!, Status = FollowUpStates.NeedsScheduling, CreatedByUserId = Uid,
                    CreatedAtUtc = now, UpdatedAtUtc = now
                };
                db.CareFollowUps.Add(next);
                await db.SaveChangesAsync();
                db.CareFollowUpEvents.Add(new CareFollowUpEvent
                {
                    CareFollowUpId = next.Id, EventType = "Created", ToStatus = next.Status,
                    ActorUserId = Uid, CreatedAtUtc = now
                });
                Audit.Record(AuditActions.FollowUpCreated, "CareFollowUp", next.Id.ToString(), AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["followUpId"] = next.Id, ["appointmentId"] = bookedId, ["clinicId"] = next.ClinicId,
                        ["newStatus"] = next.Status
                    });
                await db.SaveChangesAsync();
                if (request!.NextBookNow is not null)
                    await FollowUpBooking.BookInTransactionAsync(db, clock, Audit, next,
                        request.NextBookNow.SessionId, request.NextBookNow.StartMinutes, Uid, noShowOptions: Protection);
            }
            await tx.CommitAsync();
            return Ok(new
            {
                followUp = DoctorScope.FollowUpDto(followUp, now),
                nextFollowUp = next is null ? null : DoctorScope.FollowUpDto(next, now)
            });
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

    [HttpPost("appointments/{appointmentId:int}/wrap-up")]
    public async Task<IActionResult> WrapUp(int appointmentId, VisitWrapUpRequest request)
    {
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "encounter_not_found" });
        var appointment = await DoctorScope.OwnAppointments(db, doctorId.Value)
            .SingleOrDefaultAsync(a => a.AppointmentID == appointmentId);
        if (appointment is null) return NotFound(new { error = "encounter_not_found" });
        if (!DoctorScope.EncounterWritable(appointment))
            return Conflict(new { error = "encounter_not_writable" });
        if ((request.CompleteMilestoneIds?.Length ?? 0) > 100)
            return BadRequest(new { error = "milestone_ids_too_many" });

        var newTitle = request.NewCaseTitle?.Trim();
        var hasNewCase = !string.IsNullOrWhiteSpace(newTitle);
        if (hasNewCase && request.CaseId is not null) return BadRequest(new { error = "case_target_invalid" });
        if (hasNewCase && newTitle!.Length > 120) return BadRequest(new { error = "case_label_invalid" });
        var newPriority = string.IsNullOrWhiteSpace(request.CasePriority) ? CareCasePriorities.Routine : request.CasePriority.Trim();
        if (hasNewCase && !CareCasePriorities.All.Contains(newPriority, StringComparer.Ordinal))
            return BadRequest(new { error = "case_priority_invalid" });
        var newSummary = request.CaseSummary?.Trim() ?? "";
        var newPlan = request.CaseOngoingPlan?.Trim() ?? "";
        if (newSummary.Length > 4000 || newPlan.Length > 4000) return BadRequest(new { error = "case_text_too_long" });
        if (request.NoteBody is not null &&
            (string.IsNullOrWhiteSpace(request.NoteBody) || request.NoteBody.Length > 20000))
            return BadRequest(new { error = "note_body_invalid" });
        if ((request.CompleteMilestoneIds?.Length ?? 0) > 0 && request.CaseId is null && !hasNewCase)
            return BadRequest(new { error = "case_required" });
        var wantsNext = request.NextFollowUpDueAtUtc is not null || !string.IsNullOrWhiteSpace(request.NextFollowUpPlan);
        var nextPlan = request.NextFollowUpPlan?.Trim();
        var nowCheck = NowUtc;
        if (wantsNext)
        {
            if (request.NextFollowUpDueAtUtc is null || string.IsNullOrWhiteSpace(nextPlan) ||
                request.NextFollowUpDueAtUtc.Value.Offset != TimeSpan.Zero ||
                request.NextFollowUpDueAtUtc.Value <= UtcOffset(nowCheck) ||
                request.NextFollowUpDueAtUtc.Value > UtcOffset(nowCheck.AddYears(2)) || nextPlan.Length > 1000)
                return BadRequest(new { error = "follow_up_invalid" });
        }

        CareCase? existingCase = null;
        if (request.CaseId is int requestedCaseId)
        {
            existingCase = await DoctorScope.OwnCases(db, doctorId.Value).SingleOrDefaultAsync(c =>
                c.Id == requestedCaseId && c.PatientId == appointment.PatientID &&
                c.ClinicId == appointment.ClinicID && c.DoctorId == appointment.DoctorID);
            if (existingCase is null) return NotFound(new { error = "case_not_found" });
            if (existingCase.Status == CareCaseStates.Closed) return Conflict(new { error = "case_closed" });
        }

        var now = NowUtc;
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            CareCase? careCase = existingCase;
            if (hasNewCase)
            {
                careCase = new CareCase
                {
                    PatientId = appointment.PatientID, ClinicId = appointment.ClinicID, DoctorId = appointment.DoctorID,
                    CreatedByUserId = Uid, Label = newTitle!, SourceAppointmentId = appointment.AppointmentID,
                    Priority = newPriority, Summary = newSummary, OngoingPlan = newPlan,
                    Status = CareCaseStates.Open, Version = 1, CreatedAtUtc = now, UpdatedAtUtc = now
                };
                db.CareCases.Add(careCase);
                await db.SaveChangesAsync();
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
            }
            if (careCase is not null &&
                !await db.CareCaseEncounterLinks.AnyAsync(l => l.CareCaseId == careCase.Id && l.AppointmentId == appointmentId))
            {
                db.CareCaseEncounterLinks.Add(new CareCaseEncounterLink
                {
                    CareCaseId = careCase.Id, AppointmentId = appointmentId, LinkedByUserId = Uid, LinkedAtUtc = now
                });
                Audit.Record(AuditActions.CareCaseLinked, "CareCase", careCase.Id.ToString(), AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["careCaseId"] = careCase.Id, ["appointmentId"] = appointmentId,
                        ["clinicId"] = careCase.ClinicId
                    });
            }

            ClinicalNote? note = await db.ClinicalNotes.SingleOrDefaultAsync(n => n.AppointmentId == appointmentId);
            if (note is not null && (note.DoctorId != doctorId || note.PatientId != appointment.PatientID ||
                    note.ClinicId != appointment.ClinicID))
                throw new ApiException(404, "encounter_not_found");
            if (request.NoteBody is not null)
            {
                if (note is null)
                {
                    if (request.NoteVersion.GetValueOrDefault() != 0)
                        throw new ApiException(409, "note_version_conflict");
                    note = new ClinicalNote
                    {
                        AppointmentId = appointmentId, PatientId = appointment.PatientID,
                        ClinicId = appointment.ClinicID, DoctorId = appointment.DoctorID,
                        CareCaseId = careCase?.Id, AuthorUserId = Uid, Body = request.NoteBody,
                        Status = ClinicalNoteStates.Draft, Version = 1, CreatedAtUtc = now, UpdatedAtUtc = now
                    };
                    db.ClinicalNotes.Add(note);
                    await db.SaveChangesAsync();
                    Audit.Record(AuditActions.ClinicalNoteCreated, "ClinicalNote", note.Id.ToString(),
                        AuditOutcomes.Success,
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
                        throw new ApiException(404, "encounter_not_found");
                    if (note.Status != ClinicalNoteStates.Draft)
                        throw new ApiException(409, "note_finalized_use_addendum");
                    if (request.NoteVersion is null || request.NoteVersion.Value != note.Version)
                        throw new ApiException(409, "note_version_conflict");
                    // A draft note not yet attached to a case may be attached during wrap-up;
                    // finalized or already-cased notes stay untouched and use CareCaseNoteLink.
                    if (careCase is not null && note.CareCaseId is null) note.CareCaseId = careCase.Id;
                    note.Body = request.NoteBody;
                    note.Version++;
                    note.UpdatedAtUtc = now;
                    await db.SaveChangesAsync();
                    Audit.Record(AuditActions.ClinicalNoteUpdated, "ClinicalNote", note.Id.ToString(),
                        AuditOutcomes.Success,
                        new Dictionary<string, object?>
                        {
                            ["clinicalNoteId"] = note.Id, ["version"] = note.Version,
                            ["appointmentId"] = appointmentId, ["clinicId"] = appointment.ClinicID
                        });
                }
                await db.SaveChangesAsync();
            }
            if (careCase is not null && note is not null)
            {
                if (note.CareCaseId is null && note.Status == ClinicalNoteStates.Draft)
                    note.CareCaseId = careCase.Id;
                else if (note.CareCaseId != careCase.Id &&
                    !await db.CareCaseNoteLinks.AnyAsync(l => l.CareCaseId == careCase.Id && l.ClinicalNoteId == note.Id))
                {
                    db.CareCaseNoteLinks.Add(new CareCaseNoteLink
                    {
                        CareCaseId = careCase.Id, ClinicalNoteId = note.Id, LinkedByUserId = Uid, LinkedAtUtc = now
                    });
                    Audit.Record(AuditActions.CareCaseLinked, "CareCase", careCase.Id.ToString(), AuditOutcomes.Success,
                        new Dictionary<string, object?>
                        {
                            ["careCaseId"] = careCase.Id, ["clinicalNoteId"] = note.Id, ["clinicId"] = careCase.ClinicId
                        });
                }
            }
            if (request.FinalizeNote)
            {
                if (note is null) throw new ApiException(404, "note_not_found");
                if (note.Status != ClinicalNoteStates.Draft) throw new ApiException(409, "note_already_finalized");
                if (request.NoteBody is null &&
                    (request.NoteVersion is null || request.NoteVersion.Value != note.Version))
                    throw new ApiException(409, "note_version_conflict");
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
            }

            var completedMilestones = new List<int>();
            var milestoneIds = (request.CompleteMilestoneIds ?? Array.Empty<int>()).Distinct().ToList();
            var milestoneRows = milestoneIds.Count == 0 || careCase is null
                ? new List<CareCaseMilestone>()
                : await db.CareCaseMilestones
                    .Where(m => milestoneIds.Contains(m.Id) && m.CareCaseId == careCase.Id).ToListAsync();
            var milestoneById = milestoneRows.ToDictionary(m => m.Id);
            foreach (var milestoneId in milestoneIds)
            {
                if (careCase is null) throw new ApiException(400, "case_required");
                if (!milestoneById.TryGetValue(milestoneId, out var milestone))
                    throw new ApiException(404, "milestone_not_found");
                if (milestone.Status == MilestoneStates.Cancelled) throw new ApiException(409, "milestone_terminal");
                if (milestone.Status == MilestoneStates.Completed) continue;
                milestone.Status = MilestoneStates.Completed;
                milestone.CompletedAtUtc = now;
                milestone.CompletedByUserId = Uid;
                milestone.UpdatedAtUtc = now;
                completedMilestones.Add(milestone.Id);
                Audit.Record(AuditActions.CareCaseMilestoneChanged, "CareCaseMilestone", milestone.Id.ToString(),
                    AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["milestoneId"] = milestone.Id, ["careCaseId"] = careCase.Id,
                        ["clinicId"] = careCase.ClinicId, ["previousStatus"] = MilestoneStates.Pending,
                        ["newStatus"] = MilestoneStates.Completed
                    });
            }

            if (request.FulfillFollowUpId is int fulfillId)
            {
                var followUp = await DoctorScope.OwnFollowUps(db, doctorId.Value).SingleOrDefaultAsync(f =>
                    f.Id == fulfillId && f.PatientId == appointment.PatientID &&
                    f.ClinicId == appointment.ClinicID && f.DoctorId == appointment.DoctorID);
                if (followUp is null) throw new ApiException(404, "follow_up_not_found");
                if (followUp.Status is FollowUpStates.Completed or FollowUpStates.Cancelled)
                    throw new ApiException(409, "follow_up_terminal");
                if (followUp.BookedAppointmentId != appointmentId)
                    throw new ApiException(409, "fulfill_wrong_appointment");
                if (appointment.BookingStatusID != Lookup.Completed)
                    throw new ApiException(409, "complete_appointment_first");
                var previous = followUp.Status;
                db.Entry(followUp).Property(f => f.Version).OriginalValue = followUp.Version;
                followUp.Version++;
                followUp.Status = FollowUpStates.Completed;
                followUp.UpdatedAtUtc = now;
                db.CareFollowUpEvents.Add(new CareFollowUpEvent
                {
                    CareFollowUpId = followUp.Id, EventType = "Fulfilled", FromStatus = previous,
                    ToStatus = FollowUpStates.Completed, AppointmentId = appointmentId, ActorUserId = Uid,
                    CreatedAtUtc = now
                });
                Audit.Record(AuditActions.FollowUpFulfilled, "CareFollowUp", followUp.Id.ToString(),
                    AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["followUpId"] = followUp.Id, ["appointmentId"] = appointmentId,
                        ["clinicId"] = followUp.ClinicId, ["previousStatus"] = previous,
                        ["newStatus"] = FollowUpStates.Completed
                    });
            }

            CareFollowUp? nextFollowUp = null;
            if (wantsNext)
            {
                nextFollowUp = new CareFollowUp
                {
                    CareCaseId = careCase?.Id, PatientId = appointment.PatientID, ClinicId = appointment.ClinicID,
                    DoctorId = appointment.DoctorID, SourceAppointmentId = appointmentId,
                    DueAtUtc = request.NextFollowUpDueAtUtc!.Value.UtcDateTime,
                    RecommendedDueAtUtc = request.NextFollowUpDueAtUtc!.Value.UtcDateTime, Plan = nextPlan!,
                    Status = FollowUpStates.NeedsScheduling, CreatedByUserId = Uid,
                    CreatedAtUtc = now, UpdatedAtUtc = now
                };
                db.CareFollowUps.Add(nextFollowUp);
                await db.SaveChangesAsync();
                db.CareFollowUpEvents.Add(new CareFollowUpEvent
                {
                    CareFollowUpId = nextFollowUp.Id, EventType = "Created", ToStatus = nextFollowUp.Status,
                    ActorUserId = Uid, CreatedAtUtc = now
                });
                Audit.Record(AuditActions.FollowUpCreated, "CareFollowUp", nextFollowUp.Id.ToString(),
                    AuditOutcomes.Success,
                    new Dictionary<string, object?>
                    {
                        ["followUpId"] = nextFollowUp.Id, ["appointmentId"] = appointmentId,
                        ["clinicId"] = nextFollowUp.ClinicId, ["newStatus"] = nextFollowUp.Status
                    });
                await db.SaveChangesAsync();
                if (request.NextFollowUpBookNow is not null)
                    await FollowUpBooking.BookInTransactionAsync(db, clock, Audit, nextFollowUp,
                        request.NextFollowUpBookNow.SessionId, request.NextFollowUpBookNow.StartMinutes, Uid, noShowOptions: Protection);
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new
            {
                appointmentId, caseId = careCase?.Id,
                note = note is null ? null : new
                {
                    noteId = note.Id, status = note.Status, version = note.Version,
                    finalizedAtUtc = DoctorScope.Utc(note.FinalizedAtUtc)
                },
                completedMilestoneIds = completedMilestones,
                fulfilledFollowUpId = request.FulfillFollowUpId,
                nextFollowUp = nextFollowUp is null ? null : DoctorScope.FollowUpDto(nextFollowUp, now)
            });
        }
        catch (ApiException ex)
        {
            await tx.RollbackAsync();
            return StatusCode(ex.Status, new { error = ex.Message });
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "wrap_up_concurrency_conflict" });
        }
    }
}

public sealed record FollowUpFulfillRequest(DateTimeOffset? NextDueAtUtc = null, string? NextPlan = null,
    FollowUpBookNowRequest? NextBookNow = null);
public sealed record VisitWrapUpRequest(int? CaseId = null, string? NewCaseTitle = null, string? CasePriority = null,
    string? CaseSummary = null, string? CaseOngoingPlan = null, string? NoteBody = null, long? NoteVersion = null,
    bool FinalizeNote = false, int[]? CompleteMilestoneIds = null, int? FulfillFollowUpId = null,
    DateTimeOffset? NextFollowUpDueAtUtc = null, string? NextFollowUpPlan = null,
    FollowUpBookNowRequest? NextFollowUpBookNow = null);
