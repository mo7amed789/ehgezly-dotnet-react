using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Controllers;

/// <summary>
/// Round 7B longitudinal case registry, case thread, milestones and explicit linking.
/// Every endpoint resolves the active doctor record and the active doctor-clinic assignment;
/// cross-doctor/cross-clinic/cross-patient ids return a safe 404.
/// </summary>
[ApiController]
[Route("api/doctor-workspace")]
[Authorize(Roles = "Doctor")]
public sealed class DoctorCasesController(AppDbContext db, TimeProvider clock, AuditService? audit = null) : ControllerBase
{
    private int Uid => CurrentUser.Id(User);
    private AuditService Audit => audit ?? AuditService.ForHttp(db, HttpContext);
    private DateTime NowUtc => clock.GetUtcNow().UtcDateTime;
    private Task<int?> DoctorIdAsync() => DoctorScope.DoctorIdAsync(db, Uid);

    private static bool IsBusyOrConcurrency(Exception ex) =>
        DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex);

    private static string? MaskPhone(string? phone) =>
        string.IsNullOrWhiteSpace(phone) || phone.Length <= 3 ? phone : "***" + phone[^3..];

    private async Task<CareCase?> OwnCaseAsync(int doctorId, int caseId) =>
        await DoctorScope.OwnCases(db, doctorId)
            .Include(c => c.Patient).Include(c => c.Clinic)
            .SingleOrDefaultAsync(c => c.Id == caseId);

    private async Task<Appointment?> OwnCaseAppointmentAsync(int doctorId, CareCase careCase, int appointmentId) =>
        await DoctorScope.OwnAppointments(db, doctorId).FirstOrDefaultAsync(a =>
            a.AppointmentID == appointmentId && a.PatientID == careCase.PatientId &&
            a.ClinicID == careCase.ClinicId && a.DoctorID == careCase.DoctorId);

    private static object Header(CareCase c) =>
        DoctorScope.CaseHeaderDto(c, c.Patient.FullName, c.Patient.Phone, c.Clinic.Name);

    [HttpGet("cases")]
    public async Task<IActionResult> ListCases(int? clinicId = null, string? status = null,
        string? priority = null, string? q = null, int? skip = null, int? take = null)
    {
        if (status is not null && status != "AttentionRequired" &&
            !CareCaseStates.All.Contains(status, StringComparer.Ordinal))
            return BadRequest(new { error = "case_status_invalid" });
        if (priority is not null && !CareCasePriorities.All.Contains(priority, StringComparer.Ordinal))
            return BadRequest(new { error = "case_priority_invalid" });
        var search = q?.Trim();
        if (search is { Length: > 100 }) return BadRequest(new { error = "case_search_invalid" });

        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "workspace_not_found" });
        var clinicIds = await DoctorScope.ActiveClinicIdsAsync(db, doctorId.Value);
        var clinics = await db.Clinics.Where(c => clinicIds.Contains(c.ClinicID))
            .OrderBy(c => c.Name).Select(c => new { clinicId = c.ClinicID, clinicName = c.Name }).ToListAsync();
        if (clinicId is int requestedClinic && !clinicIds.Contains(requestedClinic))
            return NotFound(new { error = "clinic_not_found" });

        var now = NowUtc;
        var today = DateOnly.FromDateTime(CairoTime.FromUtc(now));
        var query = DoctorScope.OwnCases(db, doctorId.Value)
            .Include(c => c.Patient).Include(c => c.Clinic).Include(c => c.SourceAppointment)
            .Where(c => clinicIds.Contains(c.ClinicId));
        if (clinicId is int cid) query = query.Where(c => c.ClinicId == cid);
        if (priority is not null) query = query.Where(c => c.Priority == priority);
        if (search is { Length: > 0 })
            query = query.Where(c => c.Label.Contains(search) ||
                c.Patient.FullName.Contains(search) ||
                (c.Patient.Phone != null && c.Patient.Phone.Contains(search)));

        if (status == "AttentionRequired")
        {
            query = query.Where(c => CareCaseStates.Active.Contains(c.Status) &&
                (c.Priority == CareCasePriorities.PriorityFollowUp || c.Status == CareCaseStates.NeedsFollowUp ||
                 db.CareFollowUps.Any(f => f.CareCaseId == c.Id &&
                     (f.Status == FollowUpStates.NeedsRescheduling || f.Status == FollowUpStates.MissedAppointment ||
                      ((f.Status == FollowUpStates.NeedsScheduling || f.Status == FollowUpStates.Scheduled) &&
                       f.DueAtUtc < now))) ||
                 db.CareCaseMilestones.Any(m => m.CareCaseId == c.Id && m.Status == MilestoneStates.Pending &&
                     m.TargetDate < today)));
        }
        else if (status is not null)
        {
            query = query.Where(c => c.Status == status);
        }

        var total = await query.CountAsync();
        var (pageSkip, pageTake) = Pagination.From(HttpContext); _ = skip; _ = take;
        Pagination.SetTotal(HttpContext, total);
        var rows = await query.OrderByDescending(c => c.UpdatedAtUtc).ThenByDescending(c => c.Id)
            .Skip(pageSkip).Take(pageTake).ToListAsync();
        var caseIds = rows.Select(c => c.Id).ToList();
        var followUps = await db.CareFollowUps
            .Where(f => f.CareCaseId != null && caseIds.Contains(f.CareCaseId.Value))
            .Select(f => new { f.Id, CaseId = f.CareCaseId!.Value, f.Status, f.DueAtUtc })
            .ToListAsync();
        var milestones = await db.CareCaseMilestones.Where(m => caseIds.Contains(m.CareCaseId))
            .Select(m => new { m.CareCaseId, m.Status, m.TargetDate }).ToListAsync();
        var linkVisits = await db.CareCaseEncounterLinks.Where(l => caseIds.Contains(l.CareCaseId))
            .Select(l => new { l.CareCaseId, l.Appointment.AppointmentDate }).ToListAsync();
        var noteVisits = await db.ClinicalNotes
            .Where(n => n.CareCaseId != null && caseIds.Contains(n.CareCaseId.Value))
            .Select(n => new { CaseId = n.CareCaseId!.Value, n.Appointment.AppointmentDate }).ToListAsync();

        var followUpsByCase = followUps.GroupBy(f => f.CaseId).ToDictionary(g => g.Key, g => g.ToList());
        var milestonesByCase = milestones.GroupBy(m => m.CareCaseId).ToDictionary(g => g.Key, g => g.ToList());
        var linkVisitsByCase = linkVisits.GroupBy(v => v.CareCaseId).ToDictionary(g => g.Key, g => g.ToList());
        var noteVisitsByCase = noteVisits.GroupBy(v => v.CaseId).ToDictionary(g => g.Key, g => g.ToList());
        var items = rows.Select(c =>
        {
            var caseFollowUps = followUpsByCase.GetValueOrDefault(c.Id) ?? new();
            var active = caseFollowUps.Where(f => FollowUpStates.Active.Contains(f.Status, StringComparer.Ordinal)).ToList();
            var next = active.OrderBy(f => f.DueAtUtc).FirstOrDefault();
            var hasMissed = caseFollowUps.Any(f => f.Status is FollowUpStates.NeedsRescheduling or FollowUpStates.MissedAppointment);
            var hasOverdue = active.Any(f => f.DueAtUtc < now);
            var pending = (milestonesByCase.GetValueOrDefault(c.Id) ?? new()).Where(m => m.Status == MilestoneStates.Pending).ToList();
            var hasOverdueMilestone = pending.Any(m => m.TargetDate < today);
            var visitDates = (linkVisitsByCase.GetValueOrDefault(c.Id) ?? new()).Select(v => v.AppointmentDate)
                .Concat((noteVisitsByCase.GetValueOrDefault(c.Id) ?? new()).Select(v => v.AppointmentDate));
            if (c.SourceAppointment is not null) visitDates = visitDates.Append(c.SourceAppointment.AppointmentDate);
            var lastVisit = visitDates.OrderByDescending(d => d).FirstOrDefault();
            var needsAttention = CareCaseStates.Active.Contains(c.Status, StringComparer.Ordinal) &&
                (c.Priority == CareCasePriorities.PriorityFollowUp || c.Status == CareCaseStates.NeedsFollowUp ||
                 hasMissed || hasOverdue || hasOverdueMilestone);
            return new
            {
                // B-41: phone masked in bulk list; full number only in audited case detail.
                caseId = c.Id, patientId = c.PatientId, patientName = c.Patient.FullName, patientPhone = MaskPhone(c.Patient.Phone),
                clinicId = c.ClinicId, clinicName = c.Clinic.Name, doctorId = c.DoctorId, title = c.Label, status = c.Status,
                priority = c.Priority, version = c.Version,
                lastVisitDate = lastVisit == default ? null : DoctorScope.Day(lastVisit),
                nextFollowUpDueAtUtc = next is null ? (DateTime?)null : DoctorScope.Utc(next.DueAtUtc),
                hasOverdueFollowUp = hasOverdue, hasMissedFollowUp = hasMissed,
                pendingMilestoneCount = pending.Count, hasOverdueMilestone = hasOverdueMilestone,
                needsAttention, updatedAtUtc = DoctorScope.Utc(c.UpdatedAtUtc),
                closedAtUtc = DoctorScope.Utc(c.ClosedAtUtc)
            };
        }).ToList();
        var auditEntry = Audit.Record(AuditActions.PiiListViewed, "CareCase", "list", AuditOutcomes.Success,
            new Dictionary<string, object?> { ["count"] = items.Count, ["doctorId"] = doctorId });
        await Audit.TrySaveStandaloneAsync(auditEntry);
        return Ok(new { clinics, items, total });
    }

    [HttpGet("cases/{caseId:int}")]
    public async Task<IActionResult> GetCase(int caseId)
    {
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "case_not_found" });
        var careCase = await OwnCaseAsync(doctorId.Value, caseId);
        if (careCase is null) return NotFound(new { error = "case_not_found" });
        var now = NowUtc;
        var today = DateOnly.FromDateTime(CairoTime.FromUtc(now));

        var milestones = await db.CareCaseMilestones.Where(m => m.CareCaseId == caseId)
            .OrderBy(m => m.TargetDate).ThenBy(m => m.Id).Take(200).ToListAsync();
        var encounterLinks = await db.CareCaseEncounterLinks.Where(l => l.CareCaseId == caseId)
            .Include(l => l.Appointment).OrderBy(l => l.LinkedAtUtc).Take(200).ToListAsync();
        var notes = await db.ClinicalNotes
            .Where(n => n.PatientId == careCase.PatientId && n.ClinicId == careCase.ClinicId &&
                n.DoctorId == careCase.DoctorId &&
                n.Appointment.DoctorClinic.IsActive && n.Appointment.DoctorClinic.Doctor.IsActive &&
                n.Appointment.DoctorClinic.Clinic.IsActive &&
                (n.CareCaseId == caseId || db.CareCaseNoteLinks.Any(l => l.CareCaseId == caseId && l.ClinicalNoteId == n.Id)))
            .Include(n => n.Addenda).OrderBy(n => n.CreatedAtUtc).Take(200).ToListAsync();
        var followUps = await DoctorScope.OwnFollowUps(db, doctorId.Value)
            .Where(f => f.CareCaseId == caseId).OrderBy(f => f.DueAtUtc).Take(200).ToListAsync();
        var followUpIds = followUps.Select(f => f.Id).ToList();
        var followUpEvents = await db.CareFollowUpEvents.Where(e => followUpIds.Contains(e.CareFollowUpId))
            .OrderBy(e => e.CreatedAtUtc).Take(500).ToListAsync();
        var history = await db.CareCaseHistories.Where(h => h.CareCaseId == caseId)
            .OrderBy(h => h.CreatedAtUtc).ThenBy(h => h.Id).Take(500).ToListAsync();

        // B-41: revalidate linked encounters against the case scope before exposing reason.
        encounterLinks = encounterLinks.Where(l => l.Appointment.PatientID == careCase.PatientId &&
            l.Appointment.ClinicID == careCase.ClinicId && l.Appointment.DoctorID == careCase.DoctorId).ToList();
        var auditEntry = Audit.Record(AuditActions.ClinicalChartViewed, "CareCase", caseId.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["doctorId"] = doctorId, ["patientId"] = careCase.PatientId,
                ["clinicId"] = careCase.ClinicId, ["careCaseId"] = caseId
            });
        await Audit.TrySaveStandaloneAsync(auditEntry);
        var timeline = new List<(DateTime AtUtc, int Order, object Item)>();
        foreach (var h in history)
            timeline.Add((DoctorScope.Utc(h.CreatedAtUtc), 0, new
            {
                kind = "CaseEvent", atUtc = DoctorScope.Utc(h.CreatedAtUtc), eventType = h.EventType,
                fromStatus = h.FromStatus, toStatus = h.ToStatus, fromPriority = h.FromPriority,
                toPriority = h.ToPriority, outcome = h.Outcome, actorUserId = h.ActorUserId
            }));
        foreach (var link in encounterLinks)
        {
            var a = link.Appointment;
            var at = CairoTime.ToUtc(a.AppointmentDate, a.AppointmentTime);
            timeline.Add((DoctorScope.Utc(at), 1, new
            {
                kind = "Encounter", atUtc = DoctorScope.Utc(at), appointmentId = a.AppointmentID,
                date = DoctorScope.Day(a.AppointmentDate),
                startMinutes = a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute,
                status = Lookup.StatusName(a.BookingStatusID), reason = a.VisitReason,
                linkedAtUtc = DoctorScope.Utc(link.LinkedAtUtc)
            }));
        }
        foreach (var n in notes)
        {
            var noteAt = n.FinalizedAtUtc ?? n.CreatedAtUtc;
            timeline.Add((DoctorScope.Utc(noteAt), 2, new
            {
                kind = "Note", atUtc = DoctorScope.Utc(noteAt), noteId = n.Id, appointmentId = n.AppointmentId,
                status = n.Status, body = n.Body, version = n.Version,
                createdAtUtc = DoctorScope.Utc(n.CreatedAtUtc), finalizedAtUtc = DoctorScope.Utc(n.FinalizedAtUtc)
            }));
            foreach (var add in n.Addenda)
                timeline.Add((DoctorScope.Utc(add.CreatedAtUtc), 3, new
                {
                    kind = "Addendum", atUtc = DoctorScope.Utc(add.CreatedAtUtc), noteId = n.Id,
                    addendumId = add.Id, appointmentId = n.AppointmentId, body = add.Body,
                    authorUserId = add.AuthorUserId, createdAtUtc = DoctorScope.Utc(add.CreatedAtUtc)
                }));
        }
        foreach (var m in milestones)
        {
            var at = m.CompletedAtUtc ?? m.CreatedAtUtc;
            timeline.Add((DoctorScope.Utc(at), 4, new
            {
                kind = "Milestone", atUtc = DoctorScope.Utc(at), milestoneId = m.Id, caseId = m.CareCaseId,
                title = m.Title, description = m.Description, targetDate = DoctorScope.Day(m.TargetDate),
                status = m.Status, linkedAppointmentId = m.LinkedAppointmentId,
                createdAtUtc = DoctorScope.Utc(m.CreatedAtUtc), completedAtUtc = DoctorScope.Utc(m.CompletedAtUtc)
            }));
        }
        foreach (var f in followUps)
        {
            timeline.Add((DoctorScope.Utc(f.CreatedAtUtc), 5, new
            {
                kind = "FollowUp", atUtc = DoctorScope.Utc(f.CreatedAtUtc), followUpId = f.Id,
                status = f.Status, dueAtUtc = DoctorScope.Utc(f.DueAtUtc), plan = f.Plan,
                bookedAppointmentId = f.BookedAppointmentId,
                lastMissedAppointmentId = f.LastMissedAppointmentId, lastMissedKind = f.LastMissedKind
            }));
            foreach (var e in followUpEvents.Where(e => e.CareFollowUpId == f.Id))
                timeline.Add((DoctorScope.Utc(e.CreatedAtUtc), 6, new
                {
                    kind = "FollowUpEvent", atUtc = DoctorScope.Utc(e.CreatedAtUtc), followUpId = f.Id,
                    eventType = e.EventType, fromStatus = e.FromStatus, toStatus = e.ToStatus,
                    appointmentId = e.AppointmentId, actorUserId = e.ActorUserId
                }));
        }

        return Ok(new
        {
            header = Header(careCase),
            milestones = milestones.Select(m => DoctorScope.MilestoneDto(m, today)).ToList(),
            encounters = encounterLinks.Select(l => new
            {
                appointmentId = l.AppointmentId, clinicId = l.Appointment.ClinicID,
                date = DoctorScope.Day(l.Appointment.AppointmentDate),
                startMinutes = l.Appointment.AppointmentTime.Hour * 60 + l.Appointment.AppointmentTime.Minute,
                status = Lookup.StatusName(l.Appointment.BookingStatusID), reason = l.Appointment.VisitReason,
                linkedAtUtc = DoctorScope.Utc(l.LinkedAtUtc)
            }).ToList(),
            notes = notes.Select(n => new
            {
                noteId = n.Id, appointmentId = n.AppointmentId, clinicId = n.ClinicId, body = n.Body,
                status = n.Status, version = n.Version, authorUserId = n.AuthorUserId,
                createdAtUtc = DoctorScope.Utc(n.CreatedAtUtc), updatedAtUtc = DoctorScope.Utc(n.UpdatedAtUtc),
                finalizedAtUtc = DoctorScope.Utc(n.FinalizedAtUtc),
                addenda = n.Addenda.OrderBy(a => a.CreatedAtUtc).Select(a => new
                {
                    addendumId = a.Id, body = a.Body, authorUserId = a.AuthorUserId,
                    createdAtUtc = DoctorScope.Utc(a.CreatedAtUtc)
                }).ToList()
            }).ToList(),
            followUps = followUps.Select(f => DoctorScope.FollowUpDto(f, now)).ToList(),
            history = history.Select(h => new
            {
                historyId = h.Id, eventType = h.EventType, fromStatus = h.FromStatus, toStatus = h.ToStatus,
                fromPriority = h.FromPriority, toPriority = h.ToPriority, outcome = h.Outcome,
                actorUserId = h.ActorUserId, createdAtUtc = DoctorScope.Utc(h.CreatedAtUtc)
            }).ToList(),
            timeline = timeline.OrderBy(e => e.AtUtc).ThenBy(e => e.Order).Select(e => e.Item).ToList()
        });
    }

    [HttpPut("cases/{caseId:int}")]
    public async Task<IActionResult> UpdateCase(int caseId, CareCaseUpdateRequest request)
    {
        var title = request.Title?.Trim();
        if (string.IsNullOrWhiteSpace(title) || title.Length > 120) return BadRequest(new { error = "case_label_invalid" });
        var priority = string.IsNullOrWhiteSpace(request.Priority) ? null : request.Priority.Trim();
        if (priority is not null && !CareCasePriorities.All.Contains(priority, StringComparer.Ordinal))
            return BadRequest(new { error = "case_priority_invalid" });
        var summary = request.Summary?.Trim();
        var plan = request.OngoingPlan?.Trim();
        if ((summary?.Length ?? 0) > 4000 || (plan?.Length ?? 0) > 4000)
            return BadRequest(new { error = "case_text_too_long" });
        if (request.Status is not null &&
            (!CareCaseStates.Active.Contains(request.Status, StringComparer.Ordinal)))
            return BadRequest(new { error = "case_status_invalid" });
        if (request.Version <= 0) return BadRequest(new { error = "case_version_invalid" });

        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "case_not_found" });
        var careCase = await OwnCaseAsync(doctorId.Value, caseId);
        if (careCase is null) return NotFound(new { error = "case_not_found" });
        if (careCase.Status == CareCaseStates.Closed) return Conflict(new { error = "case_closed_reopen_first" });
        if (careCase.Version != request.Version) return Conflict(new { error = "case_version_conflict" });

        var previousStatus = careCase.Status;
        var previousPriority = careCase.Priority;
        var changedFields = new List<string>();
        if (title != careCase.Label) changedFields.Add("title");
        if (summary is not null && summary != careCase.Summary) changedFields.Add("summary");
        if (plan is not null && plan != careCase.OngoingPlan) changedFields.Add("ongoingPlan");
        if ((priority ?? careCase.Priority) != careCase.Priority) changedFields.Add("priority");
        if ((request.Status ?? careCase.Status) != careCase.Status) changedFields.Add("status");
        var newStatus = request.Status ?? careCase.Status;
        var newPriority = priority ?? careCase.Priority;
        var now = NowUtc;
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            db.Entry(careCase).Property(c => c.Version).OriginalValue = request.Version;
            careCase.Label = title;
            if (summary is not null) careCase.Summary = summary;
            if (plan is not null) careCase.OngoingPlan = plan;
            careCase.Priority = newPriority;
            careCase.Status = newStatus;
            careCase.Version++;
            careCase.UpdatedAtUtc = now;
            if (newStatus != previousStatus)
                db.CareCaseHistories.Add(new CareCaseHistory
                {
                    CareCaseId = careCase.Id, EventType = "StatusChanged", FromStatus = previousStatus,
                    ToStatus = newStatus, ActorUserId = Uid, CreatedAtUtc = now
                });
            if (newPriority != previousPriority)
                db.CareCaseHistories.Add(new CareCaseHistory
                {
                    CareCaseId = careCase.Id, EventType = "PriorityChanged", FromPriority = previousPriority,
                    ToPriority = newPriority, ActorUserId = Uid, CreatedAtUtc = now
                });
            if (newStatus == previousStatus && newPriority == previousPriority)
                db.CareCaseHistories.Add(new CareCaseHistory
                {
                    CareCaseId = careCase.Id, EventType = "Updated", FromStatus = previousStatus,
                    ToStatus = newStatus, ActorUserId = Uid, CreatedAtUtc = now
                });
            var auditEntry = Audit.Record(AuditActions.CareCaseUpdated, "CareCase", careCase.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["careCaseId"] = careCase.Id, ["clinicId"] = careCase.ClinicId,
                    ["previousStatus"] = previousStatus, ["newStatus"] = newStatus,
                    ["previousPriority"] = previousPriority, ["newPriority"] = newPriority,
                    ["version"] = careCase.Version,
                    ["changedFields"] = changedFields.Count == 0 ? "none" : string.Join(":", changedFields)
                });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(Header(careCase));
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "case_version_conflict" });
        }
    }

    [HttpPost("cases/{caseId:int}/reopen")]
    public async Task<IActionResult> ReopenCase(int caseId,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)]
        CareCaseReopenRequest? request = null)
    {
        var reason = request?.Reason?.Trim();
        if (reason is { Length: > 2000 }) return BadRequest(new { error = "case_reason_too_long" });
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "case_not_found" });
        var careCase = await OwnCaseAsync(doctorId.Value, caseId);
        if (careCase is null) return NotFound(new { error = "case_not_found" });
        if (careCase.Status != CareCaseStates.Closed) return Conflict(new { error = "case_not_closed" });
        if (request?.Version is not long expected)
            return BadRequest(new { error = "case_version_required" });
        if (expected != careCase.Version)
            return Conflict(new { error = "case_version_conflict" });
        var now = NowUtc;
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            if (request?.Version is long version)
                db.Entry(careCase).Property(c => c.Version).OriginalValue = version;
            careCase.Status = CareCaseStates.Open;
            careCase.ClosedAtUtc = null;
            careCase.ClosedOutcome = null;
            careCase.ReopenCount++;
            careCase.LastReopenedAtUtc = now;
            careCase.UpdatedAtUtc = now;
            careCase.Version++;
            db.CareCaseHistories.Add(new CareCaseHistory
            {
                CareCaseId = careCase.Id, EventType = "Reopened", FromStatus = CareCaseStates.Closed,
                ToStatus = CareCaseStates.Open, Outcome = string.IsNullOrWhiteSpace(reason) ? null : reason,
                ActorUserId = Uid, CreatedAtUtc = now
            });
            var auditEntry = Audit.Record(AuditActions.CareCaseReopened, "CareCase", careCase.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["careCaseId"] = careCase.Id, ["clinicId"] = careCase.ClinicId,
                    ["previousStatus"] = CareCaseStates.Closed, ["newStatus"] = CareCaseStates.Open,
                    ["reopenCount"] = careCase.ReopenCount, ["version"] = careCase.Version
                });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new
            {
                caseId = careCase.Id, status = careCase.Status, version = careCase.Version,
                reopenCount = careCase.ReopenCount, lastReopenedAtUtc = DoctorScope.Utc(careCase.LastReopenedAtUtc)
            });
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "case_version_conflict" });
        }
    }

    [HttpPost("cases/{caseId:int}/milestones")]
    public async Task<IActionResult> CreateMilestone(int caseId, MilestoneCreateRequest request)
    {
        var title = request.Title?.Trim();
        if (string.IsNullOrWhiteSpace(title) || title.Length > 200) return BadRequest(new { error = "milestone_title_invalid" });
        var description = request.Description?.Trim();
        if (description is { Length: > 1000 }) return BadRequest(new { error = "milestone_description_too_long" });
        var today0 = DateOnly.FromDateTime(CairoTime.FromUtc(NowUtc));
        if (request.TargetDate < today0.AddYears(-1) || request.TargetDate > today0.AddYears(2))
            return BadRequest(new { error = "milestone_target_date_invalid" });
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "case_not_found" });
        var careCase = await OwnCaseAsync(doctorId.Value, caseId);
        if (careCase is null) return NotFound(new { error = "case_not_found" });
        if (careCase.Status == CareCaseStates.Closed) return Conflict(new { error = "case_closed" });
        if (request.LinkedAppointmentId is int appointmentId &&
            await OwnCaseAppointmentAsync(doctorId.Value, careCase, appointmentId) is null)
            return NotFound(new { error = "encounter_not_found" });
        var now = NowUtc;
        var milestone = new CareCaseMilestone
        {
            CareCaseId = caseId, Title = title, Description = string.IsNullOrWhiteSpace(description) ? null : description,
            TargetDate = request.TargetDate, Status = MilestoneStates.Pending,
            LinkedAppointmentId = request.LinkedAppointmentId, CreatedByUserId = Uid,
            CreatedAtUtc = now, UpdatedAtUtc = now
        };
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            db.CareCaseMilestones.Add(milestone);
            await db.SaveChangesAsync();
            var auditEntry = Audit.Record(AuditActions.CareCaseMilestoneCreated, "CareCaseMilestone", milestone.Id.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["milestoneId"] = milestone.Id, ["careCaseId"] = caseId, ["clinicId"] = careCase.ClinicId,
                    ["newStatus"] = milestone.Status
                });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            var today = DateOnly.FromDateTime(CairoTime.FromUtc(now));
            return Ok(DoctorScope.MilestoneDto(milestone, today));
        }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            await tx.RollbackAsync();
            return Conflict(new { error = "milestone_concurrency_conflict" });
        }
    }

    [HttpPut("cases/{caseId:int}/milestones/{milestoneId:int}")]
    public async Task<IActionResult> UpdateMilestone(int caseId, int milestoneId, MilestoneUpdateRequest request)
    {
        if (request.Status is not null && !MilestoneStates.All.Contains(request.Status, StringComparer.Ordinal))
            return BadRequest(new { error = "milestone_status_invalid" });
        if (request.Title is not null && (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 200))
            return BadRequest(new { error = "milestone_title_invalid" });
        if (request.Description is { Length: > 1000 })
            return BadRequest(new { error = "milestone_description_too_long" });
        if (request.TargetDate is DateOnly td)
        {
            var today0 = DateOnly.FromDateTime(CairoTime.FromUtc(NowUtc));
            if (td < today0.AddYears(-1) || td > today0.AddYears(2))
                return BadRequest(new { error = "milestone_target_date_invalid" });
        }
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "milestone_not_found" });
        var careCase = await OwnCaseAsync(doctorId.Value, caseId);
        if (careCase is null) return NotFound(new { error = "milestone_not_found" });
        var milestone = await db.CareCaseMilestones.SingleOrDefaultAsync(m =>
            m.Id == milestoneId && m.CareCaseId == caseId);
        if (milestone is null) return NotFound(new { error = "milestone_not_found" });
        if (careCase.Status == CareCaseStates.Closed) return Conflict(new { error = "case_closed" });
        var terminal = milestone.Status is MilestoneStates.Completed or MilestoneStates.Cancelled;
        var hasEdits = request.Title is not null || request.Description is not null ||
            request.TargetDate is not null || request.LinkedAppointmentId is not null ||
            (request.Status is not null && request.Status != milestone.Status);
        if (terminal && hasEdits) return Conflict(new { error = "milestone_terminal" });
        if (request.LinkedAppointmentId is int appointmentId &&
            await OwnCaseAppointmentAsync(doctorId.Value, careCase, appointmentId) is null)
            return NotFound(new { error = "encounter_not_found" });

        var previousStatus = milestone.Status;
        var now = NowUtc;
        if (request.Title is not null) milestone.Title = request.Title.Trim();
        if (request.Description is not null)
            milestone.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        if (request.TargetDate is DateOnly target) milestone.TargetDate = target;
        if (request.LinkedAppointmentId is int linkedId) milestone.LinkedAppointmentId = linkedId;
        if (request.Status is not null)
        {
            milestone.Status = request.Status;
            if (request.Status == MilestoneStates.Completed)
            {
                milestone.CompletedAtUtc = now;
                milestone.CompletedByUserId = Uid;
            }
            else
            {
                milestone.CompletedAtUtc = null;
                milestone.CompletedByUserId = null;
            }
        }
        milestone.UpdatedAtUtc = now;
        var changed = new List<string>();
        if (request.Title is not null) changed.Add("title");
        if (request.Description is not null) changed.Add("description");
        if (request.TargetDate is not null) changed.Add("targetDate");
        if (request.LinkedAppointmentId is not null) changed.Add("linkedAppointmentId");
        if (request.Status is not null && request.Status != previousStatus) changed.Add("status");
        var auditEntry = Audit.Record(AuditActions.CareCaseMilestoneChanged, "CareCaseMilestone", milestone.Id.ToString(),
            AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["milestoneId"] = milestone.Id, ["careCaseId"] = caseId, ["clinicId"] = careCase.ClinicId,
                ["previousStatus"] = previousStatus, ["newStatus"] = milestone.Status,
                ["changedFields"] = changed.Count == 0 ? "none" : string.Join(":", changed)
            });
        try { await db.SaveChangesAsync(); }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            db.ChangeTracker.Clear();
            return Conflict(new { error = "milestone_concurrency_conflict" });
        }
        var today = DateOnly.FromDateTime(CairoTime.FromUtc(now));
        return Ok(DoctorScope.MilestoneDto(milestone, today));
    }

    [HttpPost("cases/{caseId:int}/links/encounters")]
    public async Task<IActionResult> LinkEncounter(int caseId, CaseEncounterLinkRequest request)
    {
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "case_not_found" });
        var careCase = await OwnCaseAsync(doctorId.Value, caseId);
        if (careCase is null) return NotFound(new { error = "case_not_found" });
        if (careCase.Status == CareCaseStates.Closed) return Conflict(new { error = "case_closed" });
        var appointment = await OwnCaseAppointmentAsync(doctorId.Value, careCase, request.AppointmentId);
        if (appointment is null) return NotFound(new { error = "encounter_not_found" });
        var existing = await db.CareCaseEncounterLinks.AnyAsync(l =>
            l.CareCaseId == caseId && l.AppointmentId == appointment.AppointmentID);
        if (existing) return Ok(new { linked = true, alreadyLinked = true, appointmentId = appointment.AppointmentID });
        var now = NowUtc;
        db.CareCaseEncounterLinks.Add(new CareCaseEncounterLink
        {
            CareCaseId = caseId, AppointmentId = appointment.AppointmentID, LinkedByUserId = Uid, LinkedAtUtc = now
        });
        var auditEntry = Audit.Record(AuditActions.CareCaseLinked, "CareCase", caseId.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["careCaseId"] = caseId, ["appointmentId"] = appointment.AppointmentID, ["clinicId"] = careCase.ClinicId
            });
        try { await db.SaveChangesAsync(); }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            return Conflict(new { error = "link_concurrency_conflict" });
        }
        return Ok(new { linked = true, alreadyLinked = false, appointmentId = appointment.AppointmentID });
    }

    [HttpPost("cases/{caseId:int}/links/notes")]
    public async Task<IActionResult> LinkNote(int caseId, CaseNoteLinkRequest request)
    {
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "case_not_found" });
        var careCase = await OwnCaseAsync(doctorId.Value, caseId);
        if (careCase is null) return NotFound(new { error = "case_not_found" });
        if (careCase.Status == CareCaseStates.Closed) return Conflict(new { error = "case_closed" });
        var note = await db.ClinicalNotes
            .Where(n => n.Id == request.NoteId && n.DoctorId == doctorId && n.PatientId == careCase.PatientId &&
                n.ClinicId == careCase.ClinicId && n.Appointment.DoctorClinic.IsActive &&
                n.Appointment.DoctorClinic.Doctor.IsActive && n.Appointment.DoctorClinic.Clinic.IsActive)
            .SingleOrDefaultAsync();
        if (note is null) return NotFound(new { error = "note_not_found" });
        if (note.CareCaseId is not null && note.CareCaseId != caseId)
            return Conflict(new { error = "note_linked_elsewhere" });
        var existing = await db.CareCaseNoteLinks.AnyAsync(l =>
            l.CareCaseId == caseId && l.ClinicalNoteId == note.Id);
        if (existing) return Ok(new { linked = true, alreadyLinked = true, noteId = note.Id });
        db.CareCaseNoteLinks.Add(new CareCaseNoteLink
        {
            CareCaseId = caseId, ClinicalNoteId = note.Id, LinkedByUserId = Uid, LinkedAtUtc = NowUtc
        });
        var auditEntry = Audit.Record(AuditActions.CareCaseLinked, "CareCase", caseId.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["careCaseId"] = caseId, ["clinicalNoteId"] = note.Id, ["clinicId"] = careCase.ClinicId
            });
        try { await db.SaveChangesAsync(); }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            return Conflict(new { error = "link_concurrency_conflict" });
        }
        return Ok(new { linked = true, alreadyLinked = false, noteId = note.Id });
    }

    [HttpPost("cases/{caseId:int}/links/follow-ups")]
    public async Task<IActionResult> LinkFollowUp(int caseId, CaseFollowUpLinkRequest request)
    {
        var doctorId = await DoctorIdAsync();
        if (doctorId is null) return NotFound(new { error = "case_not_found" });
        var careCase = await OwnCaseAsync(doctorId.Value, caseId);
        if (careCase is null) return NotFound(new { error = "case_not_found" });
        var followUp = await DoctorScope.OwnFollowUps(db, doctorId.Value).SingleOrDefaultAsync(f =>
            f.Id == request.FollowUpId && f.PatientId == careCase.PatientId &&
            f.ClinicId == careCase.ClinicId && f.DoctorId == careCase.DoctorId);
        if (followUp is null) return NotFound(new { error = "follow_up_not_found" });
        if (careCase.Status == CareCaseStates.Closed) return Conflict(new { error = "case_closed" });
        if (followUp.Status is FollowUpStates.Completed or FollowUpStates.Cancelled)
            return Conflict(new { error = "follow_up_terminal" });
        if (followUp.CareCaseId == caseId)
            return Ok(new { linked = true, alreadyLinked = true, followUpId = followUp.Id });
        if (followUp.CareCaseId is not null) return Conflict(new { error = "follow_up_linked_elsewhere" });
        if (careCase.Status == CareCaseStates.Closed) return Conflict(new { error = "case_closed" });
        followUp.CareCaseId = caseId;
        followUp.UpdatedAtUtc = NowUtc;
        var auditEntry = Audit.Record(AuditActions.CareCaseLinked, "CareCase", caseId.ToString(), AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["careCaseId"] = caseId, ["followUpId"] = followUp.Id, ["clinicId"] = careCase.ClinicId
            });
        try { await db.SaveChangesAsync(); }
        catch (Exception ex) when (IsBusyOrConcurrency(ex))
        {
            return Conflict(new { error = "link_concurrency_conflict" });
        }
        return Ok(new { linked = true, alreadyLinked = false, followUpId = followUp.Id });
    }
}

public sealed record CareCaseUpdateRequest(long Version, string? Title, string? Priority, string? Summary,
    string? OngoingPlan, string? Status = null);
public sealed record CareCaseReopenRequest(long? Version = null, string? Reason = null);
public sealed record MilestoneCreateRequest(string Title, string? Description, DateOnly TargetDate,
    int? LinkedAppointmentId = null);
public sealed record MilestoneUpdateRequest(string? Status = null, string? Title = null, string? Description = null,
    DateOnly? TargetDate = null, int? LinkedAppointmentId = null);
public sealed record CaseEncounterLinkRequest(int AppointmentId);
public sealed record CaseNoteLinkRequest(int NoteId);
public sealed record CaseFollowUpLinkRequest(int FollowUpId);
