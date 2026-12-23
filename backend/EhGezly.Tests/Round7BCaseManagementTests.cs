using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public sealed class Round7BCaseManagementTests
{
    private const int Doctor2Id = 2, Doctor2UserId = 5, Doctor3UserId = 6, Clinic2Id = 2;
    private const string CaseMarker = "CASE-TITLE-MARKER-7B";
    private const string SummaryMarker = "SUMMARY-MARKER-7B";
    private const string PlanMarker = "PLAN-MARKER-7B";
    private const string OutcomeMarker = "OUTCOME-MARKER-7B";
    private const string NoteMarker = "NOTE-MARKER-7B";
    private const string AddendumMarker = "ADDENDUM-MARKER-7B";
    private const string MilestoneMarker = "MILESTONE-MARKER-7B";
    private const string NextPlanMarker = "NEXT-PLAN-MARKER-7B";
    private const string DescriptionMarker = "DESCRIPTION-MARKER-7B";
    private static readonly string[] MarkerTokens =
    {
        "CASE-TITLE-MARKER-7B", "SUMMARY-MARKER-7B", "PLAN-MARKER-7B", "OUTCOME-MARKER-7B",
        "NOTE-MARKER-7B", "ADDENDUM-MARKER-7B", "MILESTONE-MARKER-7B", "NEXT-PLAN-MARKER-7B",
        "DESCRIPTION-MARKER-7B"
    };

    private static TestUtcClock FixedClock() => new(new DateTimeOffset(
        DateTime.SpecifyKind(CairoTime.ToUtc(CairoTime.Today, new TimeOnly(10, 0)), DateTimeKind.Utc)));

    private static DateTimeOffset Utc(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static DateTimeOffset CairoDue(DateOnly date, int hour, int minute) =>
        new(DateTime.SpecifyKind(CairoTime.ToUtc(date, new TimeOnly(hour, minute)), DateTimeKind.Utc));

    private static DoctorWorkspaceController Workspace(AppDbContext db, TimeProvider clock,
        int userId = DoctorUserId) => As(new DoctorWorkspaceController(db, clock), userId, "Doctor");

    private static DoctorCasesController Cases(AppDbContext db, TimeProvider clock,
        int userId = DoctorUserId) => As(new DoctorCasesController(db, clock), userId, "Doctor");

    private static DoctorVisitController Visits(AppDbContext db, TimeProvider clock,
        int userId = DoctorUserId) => As(new DoctorVisitController(db, clock), userId, "Doctor");

    private static AppointmentsController Appts(AppDbContext db, TimeProvider clock,
        int userId, params string[] roles) => As(new AppointmentsController(db, null, null, clock), userId, roles);

    private static ReceptionFollowUpsController Reception(AppDbContext db, TimeProvider clock) =>
        As(new ReceptionFollowUpsController(db, clock), ReceptionUserId, "Receptionist");

    private static PatientFollowUpsController PatientPortal(AppDbContext db, TimeProvider clock,
        int userId = PatientUserId) => As(new PatientFollowUpsController(db, clock), userId, "Patient");

    private static async Task<int> SessionId(AppDbContext db, DateOnly date,
        int doctorId = Doctor1, int clinicId = Clinic1) => await db.DoctorSessions
        .Where(s => s.DoctorID == doctorId && s.ClinicID == clinicId && s.SessionDate == date && s.IsActive)
        .Select(s => s.SessionID).FirstAsync();

    private static async Task<int> InsertAppointmentAsync(AppDbContext db, DateOnly date, int startMinutes,
        int doctorId = Doctor1, int clinicId = Clinic1, int patientId = PatientSelfId, int bookedBy = PatientUserId)
    {
        var sessionId = await SessionId(db, date, doctorId, clinicId);
        var maxQueue = await db.Appointments.Where(a => a.SessionID == sessionId)
            .MaxAsync(a => (int?)a.QueueNumber) ?? 0;
        var appointment = new Appointment
        {
            DoctorID = doctorId, ClinicID = clinicId, PatientID = patientId, BookedByUserID = bookedBy,
            // CheckedIn = met encounter (clinical writes gated on it since Round 8).
            BookingStatusID = Lookup.CheckedIn, AppointmentDate = date,
            AppointmentTime = new TimeOnly(startMinutes / 60, startMinutes % 60),
            DurationMinutes = 30, ConsultationPrice = 450m, QueueNumber = maxQueue + 1, SessionID = sessionId
        };
        db.Appointments.Add(appointment);
        await db.SaveChangesAsync();
        return appointment.AppointmentID;
    }

    private static async Task<int> CreateCaseVia(AppDbContext db, TimeProvider clock, int appointmentId,
        string title = CaseMarker, string priority = CareCasePriorities.Routine)
    {
        var created = await Result(await Workspace(db, clock).CreateCase(
            new CareCaseCreateRequest(appointmentId, title, priority, SummaryMarker, PlanMarker)));
        Assert.Equal(200, created.Status);
        return created.Body!.Value.GetProperty("caseId").GetInt32();
    }

    private static async Task<int> CreateFollowUpVia(AppDbContext db, TimeProvider clock, int appointmentId,
        int? caseId, DateTimeOffset dueAtUtc, string plan = PlanMarker, FollowUpBookNowRequest? bookNow = null)
    {
        var created = await Result(await Workspace(db, clock).CreateFollowUp(
            new CareFollowUpCreateRequest(appointmentId, caseId, dueAtUtc, plan, bookNow)));
        Assert.Equal(200, created.Status);
        return created.Body!.Value.GetProperty("id").GetInt32();
    }

    private static async Task<int> CreateDraftNoteVia(AppDbContext db, TimeProvider clock, int appointmentId,
        string body = NoteMarker, int? caseId = null, int userId = DoctorUserId)
    {
        var saved = await Result(await Workspace(db, clock, userId).SaveDraft(appointmentId,
            new ClinicalNoteDraftRequest(body, 0, caseId)));
        Assert.Equal(200, saved.Status);
        return saved.Body!.Value.GetProperty("noteId").GetInt32();
    }

    private static async Task FinalizeNoteVia(AppDbContext db, TimeProvider clock, int appointmentId)
    {
        var dbNote = await db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.AppointmentId == appointmentId);
        var finalized = await Result(await Workspace(db, clock).FinalizeNote(appointmentId,
            new VersionRequest(dbNote.Version)));
        Assert.Equal(200, finalized.Status);
    }

    private static void AssertMarkersAbsent(string raw)
    {
        foreach (var token in MarkerTokens) Assert.DoesNotContain(token, raw);
    }

    private static string[] PropertyNames(JsonElement item) =>
        item.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Worklist_Header_Priority_Close_Reopen_And_VersionConcurrency()
    {
        using var test = new TestDb();
        var db = test.Db;
        var clock = FixedClock();
        var today = CairoTime.Today;
        var date = today.AddDays(3);
        var appointmentId = await InsertAppointmentAsync(db, date, 9 * 60);
        var otherClinicAppointment = await InsertAppointmentAsync(db, date, 9 * 60, Doctor2Id, Clinic2Id, PatientSonId);
        var doctor3Appointment = await InsertAppointmentAsync(db, date, 10 * 60, Doctor3, Clinic1);

        // Round 7A legacy shape still works; trailing optional fields are additive.
        // Doctor 3 creates a case from their own encounter; Doctor 1 must not see it.
        var legacy = await Result(await Workspace(db, clock, Doctor3UserId).CreateCase(
            new CareCaseCreateRequest(doctor3Appointment, "legacy-label")));
        Assert.Equal(200, legacy.Status);
        Assert.Equal("Routine", legacy.Body!.Value.GetProperty("priority").GetString());
        Assert.Equal(1, legacy.Body.Value.GetProperty("version").GetInt32());

        var caseId = await CreateCaseVia(db, clock, appointmentId, CaseMarker, CareCasePriorities.Watch);
        db.ChangeTracker.Clear();

        var cases = Cases(db, clock);
        // Worklist search by title, phone, patient name; clinic filter; row indicators.
        foreach (var q in new[] { CaseMarker, "01000000002", "عمر" })
        {
            var listed = await Result(await cases.ListCases(q: q));
            Assert.Equal(200, listed.Status);
            var item = Assert.Single(listed.Body!.Value.GetProperty("items").EnumerateArray());
            Assert.Equal(caseId, item.GetProperty("caseId").GetInt32());
            Assert.Equal(PatientSelfId, item.GetProperty("patientId").GetInt32());
            Assert.Equal("عمر حسن", item.GetProperty("patientName").GetString());
            Assert.Equal("***002", item.GetProperty("patientPhone").GetString());
            Assert.Equal(Clinic1, item.GetProperty("clinicId").GetInt32());
            Assert.Equal(Doctor1, item.GetProperty("doctorId").GetInt32());
            Assert.Equal(CaseMarker, item.GetProperty("title").GetString());
            Assert.Equal(CareCaseStates.Open, item.GetProperty("status").GetString());
            Assert.Equal(CareCasePriorities.Watch, item.GetProperty("priority").GetString());
            Assert.Equal(1, item.GetProperty("version").GetInt32());
            Assert.Equal(date.ToString("yyyy-MM-dd"), item.GetProperty("lastVisitDate").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("nextFollowUpDueAtUtc").ValueKind);
            Assert.False(item.GetProperty("hasOverdueFollowUp").GetBoolean());
            Assert.False(item.GetProperty("hasMissedFollowUp").GetBoolean());
            Assert.Equal(0, item.GetProperty("pendingMilestoneCount").GetInt32());
            Assert.False(item.GetProperty("needsAttention").GetBoolean());
        }

        // Invalid filters are rejected; cross-doctor/unassigned clinic filters are safe 404s.
        Assert.Equal(400, (await Result(await cases.ListCases(status: "Bogus"))).Status);
        Assert.Equal(400, (await Result(await cases.ListCases(priority: "Emergency"))).Status);
        Assert.Equal(404, (await Result(await cases.ListCases(clinicId: Clinic2Id))).Status);
        var clinic1List = await Result(await cases.ListCases(clinicId: Clinic1));
        Assert.Equal(200, clinic1List.Status);
        Assert.Contains(clinic1List.Body!.Value.GetProperty("clinics").EnumerateArray(),
            c => c.GetProperty("clinicId").GetInt32() == Clinic1);

        // Other doctors in the same or another clinic see nothing and receive safe 404s.
        var doctor3Cases = Cases(db, clock, Doctor3UserId);
        var d3List = await Result(await doctor3Cases.ListCases(q: CaseMarker));
        Assert.Equal(200, d3List.Status);
        Assert.Equal(0, d3List.Body!.Value.GetProperty("total").GetInt32());
        Assert.Equal(404, (await Result(await doctor3Cases.GetCase(caseId))).Status);
        Assert.Equal(404, (await Result(await doctor3Cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(1, "hijack", "Routine", "", "", "Open")))).Status);
        Assert.Equal(404, (await Result(await doctor3Cases.ReopenCase(caseId, new CareCaseReopenRequest(1, "x")))).Status);
        Assert.Equal(404, (await Result(await doctor3Cases.CreateMilestone(caseId,
            new MilestoneCreateRequest(MilestoneMarker, null, today.AddDays(5))))).Status);
        Assert.Equal(404, (await Result(await doctor3Cases.LinkEncounter(caseId,
            new CaseEncounterLinkRequest(doctor3Appointment)))).Status);
        Assert.Equal(404, (await Result(await doctor3Cases.LinkNote(caseId, new CaseNoteLinkRequest(1)))).Status);
        Assert.Equal(404, (await Result(await doctor3Cases.LinkFollowUp(caseId, new CaseFollowUpLinkRequest(1)))).Status);
        Assert.Equal(404, (await Result(await Visits(db, clock, Doctor2UserId).Brief(PatientSelfId))).Status);

        // Optimistic concurrency on the structured header.
        Assert.Equal(400, (await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(1, "   ", "Routine", null, null)))).Status);
        Assert.Equal(400, (await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(1, CaseMarker, "Emergency", null, null)))).Status);
        Assert.Equal(400, (await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(1, CaseMarker, "Routine", new string('x', 4001), null)))).Status);
        Assert.Equal(400, (await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(1, CaseMarker, "Routine", null, null, CareCaseStates.Closed)))).Status);
        var stale = await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(99, "stale", "Routine", null, null)));
        Assert.Equal(409, stale.Status);
        Assert.Equal("case_version_conflict", stale.Body!.Value.GetProperty("error").GetString());

        var updated = await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(1, "Updated " + CaseMarker, CareCasePriorities.PriorityFollowUp,
                "Updated " + SummaryMarker, "Updated " + PlanMarker, CareCaseStates.Monitoring)));
        Assert.Equal(200, updated.Status);
        Assert.Equal("Updated " + CaseMarker, updated.Body!.Value.GetProperty("title").GetString());
        Assert.Equal(CareCasePriorities.PriorityFollowUp, updated.Body.Value.GetProperty("priority").GetString());
        Assert.Equal(CareCaseStates.Monitoring, updated.Body.Value.GetProperty("status").GetString());
        Assert.Equal("Updated " + SummaryMarker, updated.Body.Value.GetProperty("summary").GetString());
        Assert.Equal("Updated " + PlanMarker, updated.Body.Value.GetProperty("ongoingPlan").GetString());
        Assert.Equal(2, updated.Body.Value.GetProperty("version").GetInt64());

        // Stale editor loses; version conflict is a 409 and leaves the row untouched.
        var stale2 = await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(1, "losing concurrent edit", "Routine", null, null)));
        Assert.Equal(409, stale2.Status);
        db.ChangeTracker.Clear();
        var persisted = await db.CareCases.AsNoTracking().SingleAsync(c => c.Id == caseId);
        Assert.Equal("Updated " + CaseMarker, persisted.Label);
        Assert.Equal(CareCasePriorities.PriorityFollowUp, persisted.Priority);
        Assert.Equal(2, persisted.Version);

        // PriorityFollowUp puts an active case into the attention queue.
        var attention = await Result(await cases.ListCases(status: "AttentionRequired"));
        Assert.Equal(200, attention.Status);
        Assert.Contains(attention.Body!.Value.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("caseId").GetInt32() == caseId && x.GetProperty("needsAttention").GetBoolean());
        Assert.DoesNotContain(attention.Body.Value.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("caseId").GetInt32() != caseId);

        // Status NeedsFollowUp also requires attention; Open without flags does not.
        var v2 = await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(2, "Updated " + CaseMarker, CareCasePriorities.Routine,
                null, null, CareCaseStates.NeedsFollowUp)));
        Assert.Equal(200, v2.Status);
        Assert.Equal(3, v2.Body!.Value.GetProperty("version").GetInt64());
        var attentionStatus = await Result(await cases.ListCases(status: "AttentionRequired"));
        Assert.Contains(attentionStatus.Body!.Value.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("caseId").GetInt32() == caseId);
        var v3 = await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(3, "Updated " + CaseMarker, CareCasePriorities.Routine, null, null, CareCaseStates.Open)));
        Assert.Equal(200, v3.Status);
        Assert.Equal(4, v3.Body!.Value.GetProperty("version").GetInt64());
        var notAttention = await Result(await cases.ListCases(status: "AttentionRequired"));
        Assert.DoesNotContain(notAttention.Body!.Value.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("caseId").GetInt32() == caseId);
        var openFilter = await Result(await cases.ListCases(status: CareCaseStates.Open, priority: CareCasePriorities.Routine));
        Assert.Contains(openFilter.Body!.Value.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("caseId").GetInt32() == caseId);
        var monitoringFilter = await Result(await cases.ListCases(status: CareCaseStates.Monitoring));
        Assert.Equal(0, monitoringFilter.Body!.Value.GetProperty("total").GetInt32());

        // Reopen is only allowed on a closed case.
        var notClosed = await Result(await cases.ReopenCase(caseId, null));
        Assert.Equal(409, notClosed.Status);
        Assert.Equal("case_not_closed", notClosed.Body!.Value.GetProperty("error").GetString());

        // Close with outcome, timestamp, audit and version guard.
        var staleClose = await Result(await Workspace(db, clock).CloseCase(caseId,
            new CareCaseCloseRequest(3, OutcomeMarker)));
        Assert.Equal(409, staleClose.Status);
        Assert.Equal("case_version_conflict", staleClose.Body!.Value.GetProperty("error").GetString());
        var missingOutcome = await Result(await Workspace(db, clock).CloseCase(caseId,
            new CareCaseCloseRequest(4, "   ")));
        Assert.Equal(400, missingOutcome.Status);
        var closed = await Result(await Workspace(db, clock).CloseCase(caseId,
            new CareCaseCloseRequest(4, OutcomeMarker)));
        Assert.Equal(200, closed.Status);
        Assert.Equal(CareCaseStates.Closed, closed.Body!.Value.GetProperty("status").GetString());
        Assert.Equal(OutcomeMarker, closed.Body.Value.GetProperty("closedOutcome").GetString());
        Assert.Equal(5, closed.Body.Value.GetProperty("version").GetInt64());
        Assert.Equal(clock.GetUtcNow().UtcDateTime,
            closed.Body.Value.GetProperty("closedAtUtc").GetDateTimeOffset());
        Assert.Equal(409, (await Result(await cases.UpdateCase(caseId,
            new CareCaseUpdateRequest(5, "closed edit", "Routine", null, null)))).Status);
        Assert.Equal(409, (await Result(await Workspace(db, clock).CloseCase(caseId,
            new CareCaseCloseRequest(5, OutcomeMarker)))).Status);
        var closedList = await Result(await cases.ListCases(status: CareCaseStates.Closed));
        Assert.Contains(closedList.Body!.Value.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("caseId").GetInt32() == caseId);
        var attentionClosed = await Result(await cases.ListCases(status: "AttentionRequired"));
        Assert.DoesNotContain(attentionClosed.Body!.Value.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("caseId").GetInt32() == caseId);

        // Reopen with version guard, timestamp, count and audit.
        var reopenStale = await Result(await cases.ReopenCase(caseId, new CareCaseReopenRequest(4, "stale reopen")));
        Assert.Equal(409, reopenStale.Status);
        Assert.Equal("case_version_conflict", reopenStale.Body!.Value.GetProperty("error").GetString());
        var reopened = await Result(await cases.ReopenCase(caseId,
            new CareCaseReopenRequest(5, "New symptoms reported")));
        Assert.Equal(200, reopened.Status);
        Assert.Equal(CareCaseStates.Open, reopened.Body!.Value.GetProperty("status").GetString());
        Assert.Equal(6, reopened.Body.Value.GetProperty("version").GetInt64());
        Assert.Equal(1, reopened.Body.Value.GetProperty("reopenCount").GetInt32());
        Assert.Equal(clock.GetUtcNow().UtcDateTime,
            reopened.Body.Value.GetProperty("lastReopenedAtUtc").GetDateTimeOffset());

        db.ChangeTracker.Clear();
        var thread = await Result(await cases.GetCase(caseId));
        Assert.Equal(200, thread.Status);
        var header = thread.Body!.Value.GetProperty("header");
        Assert.Equal(CareCaseStates.Open, header.GetProperty("status").GetString());
        Assert.Equal(1, header.GetProperty("reopenCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, header.GetProperty("closedOutcome").ValueKind);
        Assert.Equal(JsonValueKind.Null, header.GetProperty("closedAtUtc").ValueKind);
        var history = thread.Body.Value.GetProperty("history").EnumerateArray().ToList();
        Assert.Contains(history, h => h.GetProperty("eventType").GetString() == "Created");
        Assert.Contains(history, h => h.GetProperty("eventType").GetString() == "PriorityChanged" &&
            h.GetProperty("fromPriority").GetString() == CareCasePriorities.Watch &&
            h.GetProperty("toPriority").GetString() == CareCasePriorities.PriorityFollowUp);
        Assert.Contains(history, h => h.GetProperty("eventType").GetString() == "StatusChanged" &&
            h.GetProperty("toStatus").GetString() == CareCaseStates.Monitoring);
        Assert.Contains(history, h => h.GetProperty("eventType").GetString() == "Closed" &&
            h.GetProperty("outcome").GetString() == OutcomeMarker);
        Assert.Contains(history, h => h.GetProperty("eventType").GetString() == "Reopened" &&
            h.GetProperty("outcome").GetString() == "New symptoms reported");
        var timeline = thread.Body.Value.GetProperty("timeline").EnumerateArray().ToList();
        Assert.Contains(timeline, e => e.GetProperty("kind").GetString() == "CaseEvent" &&
            e.GetProperty("eventType").GetString() == "Reopened");
        var timelineTimes = timeline.Select(e => e.GetProperty("atUtc").GetDateTimeOffset()).ToList();
        Assert.Equal(timelineTimes.OrderBy(x => x), timelineTimes);

        // Audit metadata stays IDs/codes only and never stores the clinical free text.
        var auditRows = await db.AuditLogs.AsNoTracking().ToListAsync();
        Assert.Contains(auditRows, a => a.Action == AuditActions.CareCaseUpdated);
        Assert.Contains(auditRows, a => a.Action == AuditActions.CareCaseClosed);
        Assert.Contains(auditRows, a => a.Action == AuditActions.CareCaseReopened);
        Assert.All(auditRows, row => AssertMarkersAbsent(string.Join("|",
            row.Action, row.EntityType, row.EntityId, row.Outcome, row.DetailsJson)));
    }

    [Fact]
    public async Task Milestones_Thread_Linking_PrivacyScoping_And_PreVisitBrief()
    {
        using var test = new TestDb();
        var db = test.Db;
        var clock = FixedClock();
        var today = CairoTime.Today;
        var date = today.AddDays(3);
        var appointmentId = await InsertAppointmentAsync(db, date, 9 * 60);
        var secondAppointment = await InsertAppointmentAsync(db, date, 10 * 60);
        var otherPatientAppointment = await InsertAppointmentAsync(db, date, 11 * 60, patientId: PatientSonId);
        var doctor3Appointment = await InsertAppointmentAsync(db, date, 12 * 60, Doctor3, Clinic1);
        var otherClinicAppointment = await InsertAppointmentAsync(db, date, 12 * 60, Doctor2Id, Clinic2Id, PatientSonId);

        var caseId = await CreateCaseVia(db, clock, appointmentId);
        var otherCaseId = await CreateCaseVia(db, clock, secondAppointment, "Other case");
        var cases = Cases(db, clock);

        // Note + addendum on appointment 1 and a finalized note on appointment 2 linked later.
        var noteId = await CreateDraftNoteVia(db, clock, appointmentId, NoteMarker, caseId);
        await FinalizeNoteVia(db, clock, appointmentId);
        var addendum = await Result(await Workspace(db, clock).Addendum(appointmentId,
            new ClinicalNoteAddendumRequest(AddendumMarker)));
        Assert.Equal(200, addendum.Status);
        var secondNoteId = await CreateDraftNoteVia(db, clock, secondAppointment, "Second " + NoteMarker, otherCaseId);
        await FinalizeNoteVia(db, clock, secondAppointment);

        // A finalized note from another doctor cannot be linked (404, no existence leak).
        await CreateDraftNoteVia(db, clock, doctor3Appointment, "other doctor " + NoteMarker, null, Doctor3UserId);
        var doctor3NoteId = (await db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.AppointmentId == doctor3Appointment)).Id;
        Assert.Equal(404, (await Result(await Cases(db, clock, Doctor2UserId).LinkNote(caseId,
            new CaseNoteLinkRequest(noteId)))).Status);
        Assert.Equal(404, (await Result(await cases.LinkNote(caseId,
            new CaseNoteLinkRequest(doctor3NoteId)))).Status);
        Assert.Equal(409, (await Result(await cases.LinkNote(caseId,
            new CaseNoteLinkRequest(secondNoteId)))).Status);
        Assert.Equal("note_linked_elsewhere",
            (await Result(await cases.LinkNote(caseId, new CaseNoteLinkRequest(secondNoteId)))).Body!.Value.GetProperty("error").GetString());

        // Link an unlinked finalized note to the case, idempotently, without touching immutable content.
        var thirdAppointment = await InsertAppointmentAsync(db, today.AddDays(4), 9 * 60);
        var thirdNoteId = await CreateDraftNoteVia(db, clock, thirdAppointment, "Third " + NoteMarker);
        await FinalizeNoteVia(db, clock, thirdAppointment);
        var noteBefore = await db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == thirdNoteId);
        var linkedNote = await Result(await cases.LinkNote(caseId, new CaseNoteLinkRequest(thirdNoteId)));
        Assert.Equal(200, linkedNote.Status);
        Assert.False(linkedNote.Body!.Value.GetProperty("alreadyLinked").GetBoolean());
        var linkedNoteAgain = await Result(await cases.LinkNote(caseId, new CaseNoteLinkRequest(thirdNoteId)));
        Assert.Equal(200, linkedNoteAgain.Status);
        Assert.True(linkedNoteAgain.Body!.Value.GetProperty("alreadyLinked").GetBoolean());
        var noteAfter = await db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == thirdNoteId);
        Assert.Equal(noteBefore.Body, noteAfter.Body);
        Assert.Equal(noteBefore.Version, noteAfter.Version);
        Assert.Equal(noteBefore.CareCaseId, noteAfter.CareCaseId);

        // Encounter links are restricted to the same patient, clinic and doctor.
        Assert.Equal(404, (await Result(await cases.LinkEncounter(caseId,
            new CaseEncounterLinkRequest(otherPatientAppointment)))).Status);
        Assert.Equal(404, (await Result(await cases.LinkEncounter(caseId,
            new CaseEncounterLinkRequest(doctor3Appointment)))).Status);
        Assert.Equal(404, (await Result(await cases.LinkEncounter(caseId,
            new CaseEncounterLinkRequest(otherClinicAppointment)))).Status);
        var linkedEncounter = await Result(await cases.LinkEncounter(caseId,
            new CaseEncounterLinkRequest(secondAppointment)));
        Assert.Equal(200, linkedEncounter.Status);
        Assert.False(linkedEncounter.Body!.Value.GetProperty("alreadyLinked").GetBoolean());
        Assert.True((await Result(await cases.LinkEncounter(caseId,
            new CaseEncounterLinkRequest(secondAppointment)))).Body!.Value.GetProperty("alreadyLinked").GetBoolean());

        // Milestones: create, overdue indicator, complete/cancel terminal rules, linked encounter scope.
        Assert.Equal(400, (await Result(await cases.CreateMilestone(caseId,
            new MilestoneCreateRequest("  ", null, today.AddDays(2))))).Status);
        var milestoneCreated = await Result(await cases.CreateMilestone(caseId,
            new MilestoneCreateRequest(MilestoneMarker, "First milestone", today.AddDays(5), secondAppointment)));
        Assert.Equal(200, milestoneCreated.Status);
        var milestoneId = milestoneCreated.Body!.Value.GetProperty("milestoneId").GetInt32();
        Assert.Equal(MilestoneStates.Pending, milestoneCreated.Body.Value.GetProperty("status").GetString());
        Assert.False(milestoneCreated.Body.Value.GetProperty("isOverdue").GetBoolean());
        var overdueMilestone = await Result(await cases.CreateMilestone(caseId,
            new MilestoneCreateRequest("Overdue " + MilestoneMarker, null, today.AddDays(-1))));
        Assert.Equal(200, overdueMilestone.Status);
        var overdueMilestoneId = overdueMilestone.Body!.Value.GetProperty("milestoneId").GetInt32();
        Assert.True(overdueMilestone.Body.Value.GetProperty("isOverdue").GetBoolean());
        var cancelledMilestone = await Result(await cases.CreateMilestone(caseId,
            new MilestoneCreateRequest("Cancel " + MilestoneMarker, null, today.AddDays(1))));
        var cancelledMilestoneId = cancelledMilestone.Body!.Value.GetProperty("milestoneId").GetInt32();

        // Cross-scope appointment on milestone create/update is a safe 404.
        Assert.Equal(404, (await Result(await cases.CreateMilestone(caseId,
            new MilestoneCreateRequest("bad", null, today.AddDays(2), otherPatientAppointment)))).Status);
        Assert.Equal(404, (await Result(await cases.UpdateMilestone(caseId, milestoneId,
            new MilestoneUpdateRequest(LinkedAppointmentId: doctor3Appointment)))).Status);
        Assert.Equal(404, (await Result(await cases.UpdateMilestone(otherCaseId, milestoneId,
            new MilestoneUpdateRequest(Status: MilestoneStates.Completed)))).Status);
        Assert.Equal(400, (await Result(await cases.UpdateMilestone(caseId, milestoneId,
            new MilestoneUpdateRequest(Status: "Bogus")))).Status);

        var overdueAttention = await Result(await cases.ListCases(status: "AttentionRequired"));
        var row = overdueAttention.Body!.Value.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("caseId").GetInt32() == caseId);
        Assert.Equal(3, row.GetProperty("pendingMilestoneCount").GetInt32());
        Assert.True(row.GetProperty("hasOverdueMilestone").GetBoolean());
        Assert.True(row.GetProperty("needsAttention").GetBoolean());

        var completed = await Result(await cases.UpdateMilestone(caseId, milestoneId,
            new MilestoneUpdateRequest(Status: MilestoneStates.Completed, LinkedAppointmentId: appointmentId)));
        Assert.Equal(200, completed.Status);
        Assert.Equal(MilestoneStates.Completed, completed.Body!.Value.GetProperty("status").GetString());
        Assert.Equal(clock.GetUtcNow().UtcDateTime, completed.Body.Value.GetProperty("completedAtUtc").GetDateTimeOffset());
        Assert.Equal(appointmentId, completed.Body.Value.GetProperty("linkedAppointmentId").GetInt32());
        Assert.Equal(409, (await Result(await cases.UpdateMilestone(caseId, milestoneId,
            new MilestoneUpdateRequest(Title: "tamper")))).Status);
        // Re-sending the same terminal status with no edits stays idempotent.
        Assert.Equal(200, (await Result(await cases.UpdateMilestone(caseId, milestoneId,
            new MilestoneUpdateRequest(Status: MilestoneStates.Completed)))).Status);
        var cancelled = await Result(await cases.UpdateMilestone(caseId, cancelledMilestoneId,
            new MilestoneUpdateRequest(Status: MilestoneStates.Cancelled)));
        Assert.Equal(200, cancelled.Status);
        Assert.Equal(409, (await Result(await cases.UpdateMilestone(caseId, cancelledMilestoneId,
            new MilestoneUpdateRequest(Status: MilestoneStates.Pending)))).Status);

        // Follow-up linking: same patient/clinic/doctor; already-linked or fatal conflicts.
        var unlinkedFollowUpAppointment = await InsertAppointmentAsync(db, today.AddDays(5), 9 * 60);
        var unlinkedFollowUp = await CreateFollowUpVia(db, clock, unlinkedFollowUpAppointment, null, CairoDue(today.AddDays(5), 10, 0));
        var otherFollowUp = await CreateFollowUpVia(db, clock, unlinkedFollowUpAppointment, otherCaseId, CairoDue(today.AddDays(6), 10, 0));
        Assert.Equal(404, (await Result(await cases.LinkFollowUp(caseId,
            new CaseFollowUpLinkRequest(999_999)))).Status);
        Assert.Equal(409, (await Result(await cases.LinkFollowUp(caseId,
            new CaseFollowUpLinkRequest(otherFollowUp)))).Status);
        var linkFollowUp = await Result(await cases.LinkFollowUp(caseId,
            new CaseFollowUpLinkRequest(unlinkedFollowUp)));
        Assert.Equal(200, linkFollowUp.Status);
        Assert.False(linkFollowUp.Body!.Value.GetProperty("alreadyLinked").GetBoolean());
        Assert.True((await Result(await cases.LinkFollowUp(caseId,
            new CaseFollowUpLinkRequest(unlinkedFollowUp)))).Body!.Value.GetProperty("alreadyLinked").GetBoolean());

        // Create an active follow-up on the case for the brief and thread.
        var activeFollowUpId = await CreateFollowUpVia(db, clock, appointmentId, caseId, CairoDue(today.AddDays(2), 10, 0));
        var missedFollowUpAppointment = await InsertAppointmentAsync(db, today.AddDays(6), 11 * 60);
        var missedFollowUpId = await CreateFollowUpVia(db, clock, appointmentId, caseId, CairoDue(today.AddDays(6), 11, 0));
        var bookedNow = await CreateFollowUpVia(db, clock, appointmentId, caseId, CairoDue(today.AddDays(7), 0, 0),
            PlanMarker, new FollowUpBookNowRequest(await SessionId(db, today.AddDays(7)), 10 * 60));
        db.ChangeTracker.Clear();
        // Simulate a missed follow-up through reconciliation (booked appointment no-showed).
        var bookedApptId = await db.CareFollowUps.AsNoTracking().Where(f => f.Id == bookedNow)
            .Select(f => f.BookedAppointmentId!.Value).SingleAsync();
        var bookedRow = await db.Appointments.SingleAsync(a => a.AppointmentID == bookedApptId);
        bookedRow.AppointmentDate = today.AddDays(-1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var noShow = await Result(await Appts(db, clock, ReceptionUserId, "Receptionist")
            .ChangeStatus(bookedApptId, new StatusDto { Status = "NoShow" }));
        Assert.Equal(200, noShow.Status);
        db.ChangeTracker.Clear();

        // Unified chronological thread: status/reopen, encounters, notes/addenda, milestones, follow-ups.
        var thread = await Result(await cases.GetCase(caseId));
        Assert.Equal(200, thread.Status);
        var header = thread.Body!.Value.GetProperty("header");
        Assert.Equal(CaseMarker, header.GetProperty("title").GetString());
        Assert.Equal(SummaryMarker, header.GetProperty("summary").GetString());
        Assert.Equal(PlanMarker, header.GetProperty("ongoingPlan").GetString());
        var encounters = thread.Body.Value.GetProperty("encounters").EnumerateArray()
            .Select(e => e.GetProperty("appointmentId").GetInt32()).ToList();
        Assert.Contains(appointmentId, encounters);
        Assert.Contains(secondAppointment, encounters);
        Assert.DoesNotContain(otherPatientAppointment, encounters);
        Assert.DoesNotContain(doctor3Appointment, encounters);
        var notes = thread.Body.Value.GetProperty("notes").EnumerateArray().ToList();
        Assert.Equal(2, notes.Count);
        Assert.Contains(notes, n => n.GetProperty("noteId").GetInt32() == noteId &&
            n.GetProperty("body").GetString() == NoteMarker &&
            n.GetProperty("addenda")[0].GetProperty("body").GetString() == AddendumMarker);
        Assert.Contains(notes, n => n.GetProperty("noteId").GetInt32() == thirdNoteId);
        var milestones = thread.Body.Value.GetProperty("milestones").EnumerateArray().ToList();
        Assert.Contains(milestones, m => m.GetProperty("milestoneId").GetInt32() == milestoneId &&
            m.GetProperty("status").GetString() == MilestoneStates.Completed && !m.GetProperty("isOverdue").GetBoolean());
        Assert.Contains(milestones, m => m.GetProperty("milestoneId").GetInt32() == overdueMilestoneId &&
            m.GetProperty("isOverdue").GetBoolean());
        var timeline = thread.Body.Value.GetProperty("timeline").EnumerateArray().ToList();
        Assert.Contains(timeline, e => e.GetProperty("kind").GetString() == "Encounter" &&
            e.GetProperty("appointmentId").GetInt32() == secondAppointment);
        Assert.Contains(timeline, e => e.GetProperty("kind").GetString() == "Note" &&
            e.GetProperty("noteId").GetInt32() == noteId);
        Assert.Contains(timeline, e => e.GetProperty("kind").GetString() == "Addendum" &&
            e.GetProperty("body").GetString() == AddendumMarker);
        Assert.Contains(timeline, e => e.GetProperty("kind").GetString() == "Milestone" &&
            e.GetProperty("milestoneId").GetInt32() == milestoneId);
        Assert.Contains(timeline, e => e.GetProperty("kind").GetString() == "FollowUp" &&
            e.GetProperty("followUpId").GetInt32() == bookedNow &&
            e.GetProperty("lastMissedKind").GetString() == FollowUpReconciler.NoShowKind);
        Assert.Contains(timeline, e => e.GetProperty("kind").GetString() == "FollowUpEvent" &&
            e.GetProperty("eventType").GetString() == "AppointmentNoShow");
        var times = timeline.Select(e => e.GetProperty("atUtc").GetDateTimeOffset()).ToList();
        Assert.Equal(times.OrderBy(x => x), times);

        // Pre-visit brief surfaces active/monitoring cases, last finalized note preview,
        // pending milestones and due/overdue/missed follow-ups.
        var brief = await Result(await Visits(db, clock).Brief(PatientSelfId));
        Assert.Equal(200, brief.Status);
        Assert.Equal(PatientSelfId, brief.Body!.Value.GetProperty("patient").GetProperty("id").GetInt32());
        var activeCases = brief.Body.Value.GetProperty("activeCases").EnumerateArray().ToList();
        Assert.Contains(activeCases, c => c.GetProperty("caseId").GetInt32() == caseId &&
            c.GetProperty("title").GetString() == CaseMarker &&
            c.GetProperty("priority").GetString() == CareCasePriorities.Routine &&
            c.GetProperty("pendingMilestoneCount").GetInt32() == 1);
        Assert.Contains(activeCases, c => c.GetProperty("caseId").GetInt32() == otherCaseId &&
            c.GetProperty("title").GetString() == "Other case" &&
            c.GetProperty("pendingMilestoneCount").GetInt32() == 0);
        var pendingMilestones = brief.Body.Value.GetProperty("pendingMilestones").EnumerateArray().ToList();
        Assert.Contains(pendingMilestones, m => m.GetProperty("milestoneId").GetInt32() == overdueMilestoneId &&
            m.GetProperty("isOverdue").GetBoolean());
        Assert.DoesNotContain(pendingMilestones, m => m.GetProperty("milestoneId").GetInt32() == milestoneId);
        var briefFollowUps = brief.Body.Value.GetProperty("followUps").EnumerateArray().ToList();
        Assert.Contains(briefFollowUps, f => f.GetProperty("id").GetInt32() == activeFollowUpId);
        Assert.Contains(briefFollowUps, f => f.GetProperty("id").GetInt32() == bookedNow &&
            f.GetProperty("isMissed").GetBoolean() &&
            f.GetProperty("lastMissedKind").GetString() == FollowUpReconciler.NoShowKind &&
            f.GetProperty("lastMissedAppointmentId").GetInt32() == bookedApptId);
        var lastNote = brief.Body.Value.GetProperty("lastFinalizedNote");
        Assert.Equal(thirdNoteId, lastNote.GetProperty("noteId").GetInt32());
        Assert.StartsWith("Third " + NoteMarker, lastNote.GetProperty("preview").GetString());

        // Doctor 3 has their own encounter but none of Doctor 1's cases/milestones/follow-ups/notes.
        var doctor3Brief = await Result(await Visits(db, clock, Doctor3UserId).Brief(PatientSelfId));
        Assert.Equal(200, doctor3Brief.Status);
        Assert.Empty(doctor3Brief.Body!.Value.GetProperty("activeCases").EnumerateArray());
        Assert.Empty(doctor3Brief.Body.Value.GetProperty("pendingMilestones").EnumerateArray());
        Assert.Empty(doctor3Brief.Body.Value.GetProperty("followUps").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, doctor3Brief.Body.Value.GetProperty("lastFinalizedNote").ValueKind);
        // Doctor 2 (clinic 2) has no encounter with this patient: safe 404.
        Assert.Equal(404, (await Result(await Visits(db, clock, Doctor2UserId).Brief(PatientSelfId))).Status);
        Assert.Equal(404, (await Result(await Visits(db, clock).Brief(999_999))).Status);
    }

    [Fact]
    public async Task FollowUp_Presets_SlotPreview_BookNow_And_FulfillChain()
    {
        using var test = new TestDb();
        var db = test.Db;
        var clock = FixedClock();
        var today = CairoTime.Today;
        var date = today.AddDays(3);
        var appointmentId = await InsertAppointmentAsync(db, date, 9 * 60);
        var caseId = await CreateCaseVia(db, clock, appointmentId);
        var visits = Visits(db, clock);
        var cases = Cases(db, clock);

        // Cairo-date quick presets due at end of the Cairo day (Round 8: not overdue all due-day).
        var presets = await Result(await visits.Presets());
        Assert.Equal(200, presets.Status);
        Assert.Equal("Africa/Cairo", presets.Body!.Value.GetProperty("timezone").GetString());
        var presetRows = presets.Body.Value.GetProperty("presets").EnumerateArray()
            .ToDictionary(x => x.GetProperty("key").GetString()!, x => x);
        var expectedDates = new Dictionary<string, DateOnly>
        {
            ["plus3d"] = today.AddDays(3), ["plus1w"] = today.AddDays(7), ["plus2w"] = today.AddDays(14),
            ["plus1m"] = today.AddMonths(1), ["plus3m"] = today.AddMonths(3)
        };
        Assert.Equal(expectedDates.Keys.OrderBy(x => x), presetRows.Keys.OrderBy(x => x));
        foreach (var (key, expectedDate) in expectedDates)
        {
            Assert.Equal(expectedDate.ToString("yyyy-MM-dd"), presetRows[key].GetProperty("date").GetString());
            Assert.Equal(CairoDue(expectedDate, 23, 59).AddSeconds(59),
                presetRows[key].GetProperty("dueAtUtc").GetDateTimeOffset());
        }
        Assert.Equal(404, (await Result(await Visits(db, clock, ReceptionUserId).Presets())).Status);
        Assert.Equal(404, (await Result(await Visits(db, clock, AdminUserId).Presets())).Status);

        var followUpId = await CreateFollowUpVia(db, clock, appointmentId, caseId, CairoDue(date, 0, 0));
        var dueSession = await SessionId(db, date);

        // Real-slot preview only lists active sessions for the exact doctor/clinic at/after due date.
        var slots = await Result(await visits.Slots(followUpId, 7));
        Assert.Equal(200, slots.Status);
        var slotRows = slots.Body!.Value.GetProperty("slots").EnumerateArray().ToList();
        Assert.NotEmpty(slotRows);
        var validSessions = await db.DoctorSessions.AsNoTracking()
            .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.IsActive && s.SessionDate >= date)
            .Select(s => s.SessionID).ToListAsync();
        Assert.All(slotRows, s =>
        {
            Assert.Contains(s.GetProperty("sessionId").GetInt32(), validSessions);
            Assert.Equal(30, s.GetProperty("durationMinutes").GetInt32());
            Assert.True(DateOnly.Parse(s.GetProperty("date").GetString()!) >= date);
        });
        Assert.Contains(slotRows, s => s.GetProperty("date").GetString() == date.ToString("yyyy-MM-dd") &&
            s.GetProperty("startMinutes").GetInt32() == 10 * 60);
        Assert.Equal(400, (await Result(await visits.Slots(followUpId, 0))).Status);
        Assert.Equal(400, (await Result(await visits.Slots(followUpId, 32))).Status);
        Assert.Equal(404, (await Result(await Visits(db, clock, Doctor2UserId).Slots(followUpId))).Status);
        Assert.Equal(404, (await Result(await visits.Slots(999_999))).Status);

        // Wrong doctor/clinic session and before-due slots are rejected without side effects.
        var doctor3Session = await SessionId(db, date, Doctor3, Clinic1);
        var wrongDoctor = await Result(await Appts(db, clock, DoctorUserId, "Doctor")
            .BookFollowUp(followUpId, new DoctorFollowUpBookingDto(doctor3Session, 10 * 60)));
        Assert.Equal(404, wrongDoctor.Status);
        Assert.Equal("available_session_not_found", wrongDoctor.Body!.Value.GetProperty("error").GetString());
        var beforeDueFollowUp = await CreateFollowUpVia(db, clock, appointmentId, caseId, CairoDue(date, 11, 0),
            "before-due " + PlanMarker);
        var beforeDue = await Result(await Appts(db, clock, DoctorUserId, "Doctor")
            .BookFollowUp(beforeDueFollowUp, new DoctorFollowUpBookingDto(dueSession, 10 * 60)));
        Assert.Equal(404, beforeDue.Status);
        var offGrid = await Result(await Appts(db, clock, DoctorUserId, "Doctor")
            .BookFollowUp(followUpId, new DoctorFollowUpBookingDto(dueSession, 10 * 60 + 15)));
        Assert.Equal(400, offGrid.Status);
        db.ChangeTracker.Clear();
        Assert.Equal(FollowUpStates.NeedsScheduling,
            (await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId)).Status);
        Assert.Equal(0, await db.Appointments.CountAsync(a => a.AppointmentID > appointmentId));

        // BookNow inside CreateFollowUp atomically books a real slot and records the event + audit.
        var bookedFollowUpId = await CreateFollowUpVia(db, clock, appointmentId, caseId, CairoDue(date, 0, 0),
            PlanMarker, new FollowUpBookNowRequest(dueSession, 11 * 60));
        db.ChangeTracker.Clear();
        var booked = await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == bookedFollowUpId);
        Assert.Equal(FollowUpStates.Scheduled, booked.Status);
        Assert.NotNull(booked.BookedAppointmentId);
        var bookedAppt = await db.Appointments.AsNoTracking().SingleAsync(a => a.AppointmentID == booked.BookedAppointmentId);
        Assert.Equal(PatientSelfId, bookedAppt.PatientID);
        Assert.Equal(Doctor1, bookedAppt.DoctorID);
        Assert.Equal(Clinic1, bookedAppt.ClinicID);
        Assert.Equal(Lookup.Confirmed, bookedAppt.BookingStatusID);
        Assert.Equal(11 * 60, bookedAppt.AppointmentTime.Hour * 60 + bookedAppt.AppointmentTime.Minute);
        Assert.Equal(date, bookedAppt.AppointmentDate);
        Assert.Equal(CairoTime.ToUtc(date, new TimeOnly(11, 0)), booked.DueAtUtc);
        Assert.Contains(await db.CareFollowUpEvents.AsNoTracking().Where(e => e.CareFollowUpId == bookedFollowUpId).ToListAsync(),
            e => e.EventType == "Booked" && e.AppointmentId == booked.BookedAppointmentId &&
                e.FromStatus == FollowUpStates.NeedsScheduling && e.ToStatus == FollowUpStates.Scheduled);
        var bookAudit = await db.AuditLogs.AsNoTracking().Where(a => a.Action == AuditActions.FollowUpBooked).ToListAsync();
        Assert.Contains(bookAudit, a => a.EntityId == bookedFollowUpId.ToString() &&
            a.DetailsJson!.Contains("\"method\":\"Cash\"", StringComparison.Ordinal));
        Assert.Equal(0, await db.Payments.CountAsync(p => p.AppointmentID == booked.BookedAppointmentId));
        Assert.False(await db.Appointments.Where(a => a.AppointmentID == booked.BookedAppointmentId)
            .Select(a => a.HoldExpiresAt != null).SingleAsync());

        // Slot preview for another follow-up no longer offers the booked slot.
        var previewAgain = await Result(await visits.Slots(followUpId, 7));
        Assert.Equal(200, previewAgain.Status);
        Assert.DoesNotContain(previewAgain.Body!.Value.GetProperty("slots").EnumerateArray(), s =>
            s.GetProperty("sessionId").GetInt32() == dueSession &&
            s.GetProperty("date").GetString() == date.ToString("yyyy-MM-dd") &&
            s.GetProperty("startMinutes").GetInt32() == 11 * 60);

        // Slots/fulfill reject already-scheduled follow-ups and cross-doctor ids.
        Assert.Equal(409, (await Result(await visits.Slots(bookedFollowUpId))).Status);
        Assert.Equal(404, (await Result(await Visits(db, clock, Doctor2UserId).Slots(followUpId))).Status);
        Assert.Equal(404, (await Result(await Visits(db, clock, Doctor2UserId).Fulfill(bookedFollowUpId))).Status);

        // Fulfillment requires the booked encounter to be completed; validation is explicit.
        var completeTooEarly = await Result(await visits.Fulfill(bookedFollowUpId));
        Assert.Equal(409, completeTooEarly.Status);
        Assert.Equal("complete_appointment_first", completeTooEarly.Body!.Value.GetProperty("error").GetString());
        var badNext = await Result(await visits.Fulfill(bookedFollowUpId,
            new FollowUpFulfillRequest(Utc(clock.GetUtcNow().UtcDateTime.AddDays(5)), "  ")));
        Assert.Equal(400, badNext.Status);
        var pastNext = await Result(await visits.Fulfill(bookedFollowUpId,
            new FollowUpFulfillRequest(Utc(clock.GetUtcNow().UtcDateTime.AddMinutes(-5)), NextPlanMarker)));
        Assert.Equal(400, pastNext.Status);
        var nonUtcNext = await Result(await visits.Fulfill(bookedFollowUpId,
            new FollowUpFulfillRequest(new DateTimeOffset(2027, 1, 5, 10, 0, 0, TimeSpan.FromHours(2)), NextPlanMarker)));
        Assert.Equal(400, nonUtcNext.Status);
        db.ChangeTracker.Clear();
        Assert.Equal(FollowUpStates.Scheduled,
            (await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == bookedFollowUpId)).Status);

        // Complete the booked appointment, then one-click fulfill and chain + book the next follow-up.
        var toComplete = await db.Appointments.SingleAsync(a => a.AppointmentID == booked.BookedAppointmentId);
        toComplete.BookingStatusID = Lookup.Completed;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var nextDate = today.AddDays(10);
        var nextSession = await SessionId(db, nextDate);
        var fulfilled = await Result(await visits.Fulfill(bookedFollowUpId,
            new FollowUpFulfillRequest(CairoDue(nextDate, 10, 0), NextPlanMarker,
                new FollowUpBookNowRequest(nextSession, 10 * 60))));
        Assert.Equal(200, fulfilled.Status);
        var fulfilledFollowUp = fulfilled.Body!.Value.GetProperty("followUp");
        Assert.Equal(FollowUpStates.Completed, fulfilledFollowUp.GetProperty("status").GetString());
        var nextFollowUpJson = fulfilled.Body.Value.GetProperty("nextFollowUp");
        Assert.Equal(FollowUpStates.Scheduled, nextFollowUpJson.GetProperty("status").GetString());
        Assert.Equal(caseId, nextFollowUpJson.GetProperty("caseId").GetInt32());
        Assert.Equal(NextPlanMarker, nextFollowUpJson.GetProperty("plan").GetString());
        Assert.Equal(booked.BookedAppointmentId!.Value, nextFollowUpJson.GetProperty("sourceAppointmentId").GetInt32());
        Assert.True(nextFollowUpJson.GetProperty("bookedAppointmentId").GetInt32() > 0);
        db.ChangeTracker.Clear();
        Assert.Contains(await db.CareFollowUpEvents.AsNoTracking()
            .Where(e => e.CareFollowUpId == bookedFollowUpId).ToListAsync(),
            e => e.EventType == "Fulfilled" && e.ToStatus == FollowUpStates.Completed &&
                e.AppointmentId == booked.BookedAppointmentId);
        var nextId = nextFollowUpJson.GetProperty("id").GetInt32();
        Assert.Contains(await db.CareFollowUpEvents.AsNoTracking()
            .Where(e => e.CareFollowUpId == nextId).ToListAsync(), e => e.EventType == "Booked");
        Assert.Equal(404, (await Result(await Visits(db, clock, Doctor2UserId).Fulfill(bookedFollowUpId))).Status);
        var terminal = await Result(await visits.Fulfill(bookedFollowUpId));
        Assert.Equal(409, terminal.Status);
        Assert.Equal("follow_up_terminal", terminal.Body!.Value.GetProperty("error").GetString());

        // Chained follow-up is linked to the same case and shows in the thread.
        db.ChangeTracker.Clear();
        var thread = await Result(await cases.GetCase(caseId));
        Assert.Contains(thread.Body!.Value.GetProperty("followUps").EnumerateArray(),
            f => f.GetProperty("id").GetInt32() == nextId && f.GetProperty("status").GetString() == FollowUpStates.Scheduled);
    }

    [Fact]
    public async Task FollowUpReconciliation_Cancel_NoShow_And_HoldExpiry_SurfaceInAttentionAndBrief()
    {
        using var test = new TestDb();
        var db = test.Db;
        var clock = FixedClock();
        var today = CairoTime.Today;
        var date = today.AddDays(3);
        var appointmentId = await InsertAppointmentAsync(db, date, 9 * 60);
        var caseId = await CreateCaseVia(db, clock, appointmentId);
        var cases = Cases(db, clock);
        var sessions = await db.DoctorSessions.AsNoTracking()
            .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date && s.IsActive)
            .Select(s => s.SessionID).SingleAsync();

        // Create follow-up with BookNow, then cancel the linked appointment.
        var followUpId = await CreateFollowUpVia(db, clock, appointmentId, caseId, CairoDue(date, 0, 0),
            PlanMarker, new FollowUpBookNowRequest(sessions, 10 * 60));
        db.ChangeTracker.Clear();
        var bookedApptId = await db.CareFollowUps.AsNoTracking().Where(f => f.Id == followUpId)
            .Select(f => f.BookedAppointmentId!.Value).SingleAsync();
        var cancel = await Result(await Appts(db, clock, PatientUserId, "Patient")
            .ChangeStatus(bookedApptId, new StatusDto { Status = "Cancelled" }));
        Assert.Equal(200, cancel.Status);
        db.ChangeTracker.Clear();
        var afterCancel = await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId);
        Assert.Equal(FollowUpStates.NeedsRescheduling, afterCancel.Status);
        Assert.Null(afterCancel.BookedAppointmentId);
        Assert.Equal(bookedApptId, afterCancel.LastMissedAppointmentId);
        Assert.Equal(FollowUpReconciler.CancelledKind, afterCancel.LastMissedKind);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, afterCancel.LastMissedAtUtc);
        Assert.Contains(await db.CareFollowUpEvents.AsNoTracking().Where(e => e.CareFollowUpId == followUpId).ToListAsync(),
            e => e.EventType == "AppointmentCancelled" && e.FromStatus == FollowUpStates.Scheduled &&
                e.ToStatus == FollowUpStates.NeedsRescheduling && e.AppointmentId == bookedApptId);
        var reconcileAudit = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == AuditActions.FollowUpReconciled).ToListAsync();
        Assert.Contains(reconcileAudit, a => a.EntityId == followUpId.ToString() &&
            a.DetailsJson!.Contains("\"newStatus\":\"NeedsRescheduling\"", StringComparison.Ordinal));

        // Attention queue and worklist indicators surface the missed/cancelled follow-up.
        var attention = await Result(await cases.ListCases(status: "AttentionRequired"));
        var row = attention.Body!.Value.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("caseId").GetInt32() == caseId);
        Assert.True(row.GetProperty("hasMissedFollowUp").GetBoolean());
        Assert.True(row.GetProperty("needsAttention").GetBoolean());
        var usual = await Result(await cases.ListCases(q: CaseMarker));
        var usualRow = Assert.Single(usual.Body!.Value.GetProperty("items").EnumerateArray());
        Assert.True(usualRow.GetProperty("hasMissedFollowUp").GetBoolean());
        var brief = await Result(await Visits(db, clock).Brief(PatientSelfId));
        var briefFollowUp = brief.Body!.Value.GetProperty("followUps").EnumerateArray()
            .Single(f => f.GetProperty("id").GetInt32() == followUpId);
        Assert.True(briefFollowUp.GetProperty("isMissed").GetBoolean());
        Assert.Equal(FollowUpReconciler.CancelledKind, briefFollowUp.GetProperty("lastMissedKind").GetString());
        Assert.Equal(bookedApptId, briefFollowUp.GetProperty("lastMissedAppointmentId").GetInt32());

        // Receptionist reschedules from the attention queue via the shared real-slot path.
        var reslots = await Result(await Reception(db, clock).Slots(followUpId, 14));
        Assert.Equal(200, reslots.Status);
        var rebookSlot = reslots.Body!.Value.GetProperty("slots").EnumerateArray().First();
        var newSessionId = rebookSlot.GetProperty("sessionId").GetInt32();
        var newStart = rebookSlot.GetProperty("startMinutes").GetInt32();
        var rebooked = await Result(await Reception(db, clock).Book(followUpId,
            new DoctorFollowUpBookingDto(newSessionId, newStart)));
        Assert.Equal(200, rebooked.Status);
        Assert.Equal(FollowUpStates.Scheduled, rebooked.Body!.Value.GetProperty("status").GetString());
        var secondApptId = rebooked.Body.Value.GetProperty("linkedAppointmentId").GetInt32();
        Assert.True(secondApptId > 0);

        // No-show reconciliation: move the linked encounter to the past so reception may mark no-show.
        db.ChangeTracker.Clear();
        var secondAppt = await db.Appointments.SingleAsync(a => a.AppointmentID == secondApptId);
        secondAppt.AppointmentDate = today.AddDays(-1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var noShow = await Result(await Appts(db, clock, ReceptionUserId, "Receptionist")
            .ChangeStatus(secondApptId, new StatusDto { Status = "NoShow" }));
        Assert.Equal(200, noShow.Status);
        db.ChangeTracker.Clear();
        var afterNoShow = await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId);
        Assert.Equal(FollowUpStates.MissedAppointment, afterNoShow.Status);
        Assert.Null(afterNoShow.BookedAppointmentId);
        Assert.Equal(secondApptId, afterNoShow.LastMissedAppointmentId);
        Assert.Equal(FollowUpReconciler.NoShowKind, afterNoShow.LastMissedKind);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, afterNoShow.LastMissedAtUtc);
        Assert.Contains(await db.CareFollowUpEvents.AsNoTracking().Where(e => e.CareFollowUpId == followUpId).ToListAsync(),
            e => e.EventType == "AppointmentNoShow" && e.ToStatus == FollowUpStates.MissedAppointment &&
                e.AppointmentId == secondApptId);
        Assert.True((await Result(await Visits(db, clock).Brief(PatientSelfId))).Body!.Value
            .GetProperty("followUps").EnumerateArray().Single(f => f.GetProperty("id").GetInt32() == followUpId)
            .GetProperty("isMissed").GetBoolean());

        // After a no-show the follow-up is MissedAppointment. Round 8 (B-35): the patient
        // CAN see and rebook it (previously reception-only, which stranded the patient).
        var patientMine = await Result(await PatientPortal(db, clock).Mine());
        Assert.Equal(200, patientMine.Status);
        Assert.Contains(patientMine.Body!.Value.EnumerateArray(),
            f => f.GetProperty("followUpId").GetInt32() == followUpId);
        Assert.Equal(200, (await Result(await PatientPortal(db, clock).Slots(followUpId, 14))).Status);
        var receptionQueue = await Result(await Reception(db, clock).Queue());
        Assert.Equal(200, receptionQueue.Status);
        var queued = Assert.Single(receptionQueue.Body!.Value.EnumerateArray());
        Assert.Equal(followUpId, queued.GetProperty("followUpId").GetInt32());
        Assert.Equal(FollowUpStates.MissedAppointment, queued.GetProperty("status").GetString());

        // Reception rebooks the missed follow-up from the queue.
        var reslots2 = await Result(await Reception(db, clock).Slots(followUpId, 14));
        Assert.Equal(200, reslots2.Status);
        var reslot = reslots2.Body!.Value.GetProperty("slots").EnumerateArray().FirstOrDefault();
        Assert.True(reslot.ValueKind == JsonValueKind.Object);
        var third = await Result(await Reception(db, clock).Book(followUpId,
            new DoctorFollowUpBookingDto(reslot.GetProperty("sessionId").GetInt32(),
                reslot.GetProperty("startMinutes").GetInt32())));
        Assert.Equal(200, third.Status);
        var thirdApptId = third.Body!.Value.GetProperty("linkedAppointmentId").GetInt32();
        db.ChangeTracker.Clear();
        var patientMineBooked = await Result(await PatientPortal(db, clock).Mine());
        var patientBookedRow = Assert.Single(patientMineBooked.Body!.Value.EnumerateArray());
        Assert.Equal(followUpId, patientBookedRow.GetProperty("followUpId").GetInt32());
        Assert.Equal(FollowUpStates.Scheduled, patientBookedRow.GetProperty("status").GetString());
        Assert.Equal(thirdApptId, patientBookedRow.GetProperty("linkedAppointmentId").GetInt32());
        Assert.Equal(409, (await Result(await PatientPortal(db, clock).Slots(followUpId, 14))).Status);
        Assert.Equal(409, (await Result(await PatientPortal(db, clock).Book(followUpId,
            new DoctorFollowUpBookingDto(reslot.GetProperty("sessionId").GetInt32(),
                reslot.GetProperty("startMinutes").GetInt32())))).Status);

        // Hold-expiry reconciliation flips the linked appointment back to NeedsRescheduling.
        var holdAppt = await db.Appointments.SingleAsync(a => a.AppointmentID == thirdApptId);
        holdAppt.BookingStatusID = Lookup.Pending;
        holdAppt.CreatedAt = clock.GetUtcNow().UtcDateTime.AddMinutes(-30);
        holdAppt.HoldExpiresAt = clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var expired = await SchedulingService.ExpireHoldsAsync(db, "hold_expiry", clock);
        Assert.True(expired >= 1);
        db.ChangeTracker.Clear();
        var afterExpiry = await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId);
        Assert.Equal(FollowUpStates.NeedsRescheduling, afterExpiry.Status);
        Assert.Equal(thirdApptId, afterExpiry.LastMissedAppointmentId);
        Assert.Equal(FollowUpReconciler.CancelledKind, afterExpiry.LastMissedKind);
        Assert.Contains(await db.CareFollowUpEvents.AsNoTracking().Where(e => e.CareFollowUpId == followUpId).ToListAsync(),
            e => e.EventType == "AppointmentCancelled" && e.AppointmentId == thirdApptId);

        // Patient self-booking from NeedsRescheduling uses a real slot and cashes only (no hold/payment).
        var patientMineReschedule = await Result(await PatientPortal(db, clock).Mine());
        var rescheduleRow = Assert.Single(patientMineReschedule.Body!.Value.EnumerateArray());
        Assert.Equal(FollowUpStates.NeedsRescheduling, rescheduleRow.GetProperty("status").GetString());
        var patientSlots = await Result(await PatientPortal(db, clock).Slots(followUpId, 14));
        Assert.Equal(200, patientSlots.Status);
        var patientSlot = patientSlots.Body!.Value.GetProperty("slots").EnumerateArray().First();
        var patientBooked = await Result(await PatientPortal(db, clock).Book(followUpId,
            new DoctorFollowUpBookingDto(patientSlot.GetProperty("sessionId").GetInt32(),
                patientSlot.GetProperty("startMinutes").GetInt32())));
        Assert.Equal(200, patientBooked.Status);
        Assert.Equal(FollowUpStates.Scheduled, patientBooked.Body!.Value.GetProperty("status").GetString());
        var fourthApptId = patientBooked.Body.Value.GetProperty("linkedAppointmentId").GetInt32();
        db.ChangeTracker.Clear();
        var fourth = await db.Appointments.AsNoTracking().SingleAsync(a => a.AppointmentID == fourthApptId);
        Assert.Equal(PatientSelfId, fourth.PatientID);
        Assert.Equal(Doctor1, fourth.DoctorID);
        Assert.Equal(Clinic1, fourth.ClinicID);
        Assert.Equal(Lookup.Confirmed, fourth.BookingStatusID);
        Assert.Null(fourth.HoldExpiresAt);
        Assert.Equal(0, await db.Payments.CountAsync(p => p.AppointmentID == fourthApptId));

        var auditAfterExpiry = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == AuditActions.FollowUpReconciled).ToListAsync();
        Assert.True(auditAfterExpiry.Count(a => a.EntityId == followUpId.ToString()) >= 3);
        Assert.All(auditAfterExpiry, a => AssertMarkersAbsent(string.Join("|",
            a.Action, a.EntityType, a.EntityId, a.Outcome, a.DetailsJson)));
    }

    [Fact]
    public async Task Round7BMigration_UpgradesDisposableRound7ADatabase_PreservesTriggersAndBackfillsDefaults()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var db = new AppDbContext(options))
        {
            const string round7A = "20261222155125_Round7ADoctorWorkspace";
            await db.GetService<IMigrator>().MigrateAsync(round7A);
            // Seed base reference/demo rows on the Round 7A schema, then create a pre-existing
            // Round 7A case row (old columns only), a finalized note and an addendum.
            await TestKit.SeedLegacyDemoRowsAsync(db);
            // Raw SQL: current DoctorSession model has IsBookable, absent on Round 7A schema.
            var sessionRow = await db.Database.SqlQueryRaw<LegacySessionRow>(
                "SELECT SessionID AS SessionID, SessionDate AS SessionDate FROM DoctorSessions " +
                "WHERE DoctorID = 1 AND ClinicID = 1 ORDER BY SessionID LIMIT 1").SingleAsync();
            var session = new { SessionID = sessionRow.SessionID, SessionDate = DateOnly.Parse(sessionRow.SessionDate) };
            // Raw insert: current Appointment model has columns absent on the Round 7A schema.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO Appointments (DoctorID, ClinicID, PatientID, BookedByUserID, BookingStatusID,
                  AppointmentDate, AppointmentTime, DurationMinutes, ConsultationPrice, QueueNumber, SessionID, CreatedAt)
                VALUES (1, 1, 1, 2, {Lookup.Confirmed}, {session.SessionDate.ToString("yyyy-MM-dd")}, '09:00:00',
                  30, '450.0', 1, {session.SessionID}, '2026-01-01')
                """);
            var appointmentId = await db.Database.SqlQueryRaw<int>(
                "SELECT AppointmentID AS Value FROM Appointments").SingleAsync();
            var appointment = new { AppointmentID = appointmentId };
            db.ChangeTracker.Clear();
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"CareCases\" (\"PatientId\",\"ClinicId\",\"DoctorId\",\"CreatedByUserId\",\"Label\",\"Status\",\"CreatedAtUtc\",\"UpdatedAtUtc\") " +
                "VALUES (1, 1, 1, 4, 'legacy-round7a-case', 'Open', '2026-12-22 10:00:00', '2026-12-22 10:00:00')");
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"ClinicalNotes\" (\"AppointmentId\",\"CareCaseId\",\"PatientId\",\"ClinicId\",\"DoctorId\",\"AuthorUserId\",\"Body\",\"Status\",\"Version\",\"CreatedAtUtc\",\"UpdatedAtUtc\",\"FinalizedAtUtc\") " +
                "VALUES ({0}, 1, 1, 1, 1, 4, 'legacy note', 'Finalized', 1, '2026-12-22 10:00:00', '2026-12-22 10:00:00', '2026-12-22 10:00:00')",
                appointment.AppointmentID);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"ClinicalNoteAddenda\" (\"ClinicalNoteId\",\"AuthorUserId\",\"Body\",\"CreatedAtUtc\") " +
                "VALUES (1, 4, 'legacy addendum', '2026-12-22 10:00:00')");
            // Triggers are enforced before the upgrade.
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(
                "UPDATE \"ClinicalNotes\" SET \"Body\" = 'tamper' WHERE \"Id\" = 1"));

            var pending = await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true);
            Assert.Equal("20261223035544_Round7BCaseManagement", pending[0]);
            Assert.Empty(await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true));
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.Equal(db.Database.GetMigrations().Count(), applied.Count);
            Assert.Contains("20261223035544_Round7BCaseManagement", applied);
        }

        await using (var verify = new AppDbContext(options))
        {
            var legacy = await verify.CareCases.AsNoTracking().SingleAsync(c => c.Label == "legacy-round7a-case");
            Assert.Equal(CareCasePriorities.Routine, legacy.Priority);
            Assert.Equal(1, legacy.Version);
            Assert.Equal("", legacy.Summary);
            Assert.Equal("", legacy.OngoingPlan);
            Assert.Equal(0, legacy.ReopenCount);
            Assert.Null(legacy.ClosedOutcome);
            Assert.Null(legacy.LastReopenedAtUtc);
            Assert.Null(legacy.SourceAppointmentId);
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN " +
            "('CareCaseEncounterLinks','CareCaseHistories','CareCaseMilestones','CareCaseNoteLinks','CareFollowUpEvents')";
        Assert.Equal(5L, await cmd.ExecuteScalarAsync());
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name IN " +
            "('trg_ClinicalNotes_Finalized_NoUpdate','trg_ClinicalNotes_Finalized_NoDelete'," +
            "'trg_ClinicalNoteAddenda_NoUpdate','trg_ClinicalNoteAddenda_NoDelete')";
        Assert.Equal(4L, await cmd.ExecuteScalarAsync());
        // Round 7A immutability triggers still reject after the Round 7B migration.
        await using (var verify = new AppDbContext(options))
        {
            await Assert.ThrowsAsync<SqliteException>(() => verify.Database.ExecuteSqlRawAsync(
                "UPDATE \"ClinicalNotes\" SET \"Body\" = 'tamper' WHERE \"Id\" = 1"));
            await Assert.ThrowsAsync<SqliteException>(() => verify.Database.ExecuteSqlRawAsync(
                "DELETE FROM \"ClinicalNotes\" WHERE \"Id\" = 1"));
            await Assert.ThrowsAsync<SqliteException>(() => verify.Database.ExecuteSqlRawAsync(
                "UPDATE \"ClinicalNoteAddenda\" SET \"Body\" = 'tamper' WHERE \"Id\" = 1"));
            await Assert.ThrowsAsync<SqliteException>(() => verify.Database.ExecuteSqlRawAsync(
                "DELETE FROM \"ClinicalNoteAddenda\" WHERE \"Id\" = 1"));
            // New tables accept writes and upgraded defaults apply.
            await verify.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"CareCaseHistories\" (\"CareCaseId\",\"EventType\",\"ToStatus\",\"ActorUserId\",\"CreatedAtUtc\") " +
                "VALUES (1, 'Migrated', 'Open', 4, '2026-12-23 10:00:00')");
            await verify.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"CareCaseMilestones\" (\"CareCaseId\",\"Title\",\"TargetDate\",\"Status\",\"CreatedByUserId\",\"CreatedAtUtc\",\"UpdatedAtUtc\") " +
                "VALUES (1, 'legacy milestone', '2026-12-30', 'Pending', 4, '2026-12-23 10:00:00', '2026-12-23 10:00:00')");
            Assert.Equal(1, await verify.CareCaseHistories.CountAsync());
            Assert.Equal(1, await verify.CareCaseMilestones.CountAsync());
        }
    }

    [Fact]
    public async Task ReceptionAndPatientHandoffs_StrictPrivacyProjection_ClinicScope_And_CashOnly()
    {
        using var test = new TestDb();
        var db = test.Db;
        var clock = FixedClock();
        var today = CairoTime.Today;
        var date = today.AddDays(3);
        var appointmentId = await InsertAppointmentAsync(db, date, 9 * 60);
        var caseId = await CreateCaseVia(db, clock, appointmentId);

        var firstFollowUp = await CreateFollowUpVia(db, clock, appointmentId, caseId, CairoDue(date, 0, 0));
        var secondFollowUp = await CreateFollowUpVia(db, clock, appointmentId, caseId,
            CairoDue(date.AddDays(1), 0, 0), "second " + PlanMarker);

        // A follow-up at another clinic/doctor is hidden from clinic 1 reception, but visible to its owner.
        // 12:00, not 09:00: Round 8 patient-overlap trigger forbids the same patient
        // holding two overlapping appointments with different doctors.
        var otherClinicAppt = await InsertAppointmentAsync(db, date, 12 * 60, Doctor2Id, Clinic2Id, PatientSelfId);
        var otherClinicFollowUp = new CareFollowUp
        {
            PatientId = PatientSelfId, ClinicId = Clinic2Id, DoctorId = Doctor2Id,
            SourceAppointmentId = otherClinicAppt, DueAtUtc = CairoDue(date, 10, 0).UtcDateTime,
            Plan = "other clinic " + PlanMarker, Status = FollowUpStates.NeedsScheduling,
            CreatedByUserId = Doctor2UserId, CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
            UpdatedAtUtc = clock.GetUtcNow().UtcDateTime
        };
        db.CareFollowUps.Add(otherClinicFollowUp);

        // A follow-up for a patient owned by another account must never appear in this patient's portal.
        var outsider = new Patient { OwnerUserID = AdminUserId, FullName = "Outsider Patient", RelationshipType = "Self", Phone = "01000000099" };
        db.Patients.Add(outsider);
        await db.SaveChangesAsync();
        var outsiderAppt = await InsertAppointmentAsync(db, date, 11 * 60, patientId: outsider.PatientID);
        var outsiderFollowUp = new CareFollowUp
        {
            PatientId = outsider.PatientID, ClinicId = Clinic1, DoctorId = Doctor1,
            SourceAppointmentId = outsiderAppt, DueAtUtc = CairoDue(date, 11, 0).UtcDateTime,
            Plan = "outsider " + PlanMarker, Status = FollowUpStates.NeedsScheduling,
            CreatedByUserId = DoctorUserId, CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
            UpdatedAtUtc = clock.GetUtcNow().UtcDateTime
        };
        db.CareFollowUps.Add(outsiderFollowUp);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var reception = Reception(db, clock);
        var patientPortal = PatientPortal(db, clock);
        var queueResult = await Result(await reception.Queue());
        Assert.Equal(200, queueResult.Status);
        var queueRaw = queueResult.Body!.Value.GetRawText();
        AssertMarkersAbsent(queueRaw);
        var queueItems = queueResult.Body.Value.EnumerateArray().ToList();
        Assert.DoesNotContain(queueItems, x => x.GetProperty("followUpId").GetInt32() == otherClinicFollowUp.Id);
        Assert.Contains(queueItems, x => x.GetProperty("followUpId").GetInt32() == firstFollowUp);
        Assert.Contains(queueItems, x => x.GetProperty("followUpId").GetInt32() == outsiderFollowUp.Id);
        var receptionKeys = new[]
        {
            "clinicId", "doctorId", "doctorName", "followUpId", "linkedAppointmentId", "patientId",
            "patientName", "patientPhone", "recommendedAtUtc", "status"
        };
        foreach (var item in queueItems) Assert.Equal(receptionKeys, PropertyNames(item));
        var row = queueItems.Single(x => x.GetProperty("followUpId").GetInt32() == firstFollowUp);
        Assert.Equal(Clinic1, row.GetProperty("clinicId").GetInt32());
        Assert.Equal(Doctor1, row.GetProperty("doctorId").GetInt32());
        Assert.Equal("د. سارة أحمد", row.GetProperty("doctorName").GetString());
        Assert.Equal(PatientSelfId, row.GetProperty("patientId").GetInt32());
        Assert.Equal("عمر حسن", row.GetProperty("patientName").GetString());
        Assert.Equal("***002", row.GetProperty("patientPhone").GetString());
        Assert.Equal(FollowUpStates.NeedsScheduling, row.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("linkedAppointmentId").ValueKind);

        // Clinic scoping: receptionist only reaches clinic 1; cross-clinic ids are safe 404s.
        Assert.Equal(404, (await Result(await reception.Queue(clinicId: Clinic2Id))).Status);
        Assert.Equal(404, (await Result(await reception.Slots(otherClinicFollowUp.Id))).Status);
        Assert.Equal(404, (await Result(await reception.Book(otherClinicFollowUp.Id,
            new DoctorFollowUpBookingDto(await SessionId(db, date, Doctor2Id, Clinic2Id), 10 * 60)))).Status);

        // Reception books the exact patient/doctor/clinic slot with cash only (no hold, no payment).
        var receptionSlots = await Result(await reception.Slots(firstFollowUp, 7));
        Assert.Equal(200, receptionSlots.Status);
        AssertMarkersAbsent(receptionSlots.Body!.Value.GetRawText());
        var slot = receptionSlots.Body.Value.GetProperty("slots").EnumerateArray().First();
        var sessionId = slot.GetProperty("sessionId").GetInt32();
        var startMinutes = slot.GetProperty("startMinutes").GetInt32();
        var booked = await Result(await reception.Book(firstFollowUp, new DoctorFollowUpBookingDto(sessionId, startMinutes)));
        Assert.Equal(200, booked.Status);
        AssertMarkersAbsent(booked.Body!.Value.GetRawText());
        Assert.Equal(FollowUpStates.Scheduled, booked.Body.Value.GetProperty("status").GetString());
        var bookedApptId = booked.Body.Value.GetProperty("linkedAppointmentId").GetInt32();
        Assert.Equal(409, (await Result(await reception.Book(firstFollowUp,
            new DoctorFollowUpBookingDto(sessionId, startMinutes)))).Status);
        db.ChangeTracker.Clear();
        var receptionAppt = await db.Appointments.AsNoTracking().SingleAsync(a => a.AppointmentID == bookedApptId);
        Assert.Equal(PatientSelfId, receptionAppt.PatientID);
        Assert.Equal(Doctor1, receptionAppt.DoctorID);
        Assert.Equal(Clinic1, receptionAppt.ClinicID);
        Assert.Equal(Lookup.Confirmed, receptionAppt.BookingStatusID);
        Assert.Null(receptionAppt.HoldExpiresAt);
        Assert.Equal(0, await db.Payments.CountAsync(p => p.AppointmentID == bookedApptId));
        Assert.Contains(await db.AuditLogs.AsNoTracking().Where(a => a.Action == AuditActions.FollowUpBooked).ToListAsync(),
            a => a.EntityId == firstFollowUp.ToString() && a.DetailsJson!.Contains("\"method\":\"Cash\"", StringComparison.Ordinal));

        // Patient portal exposes only own open follow-ups with the exact scheduling-only shape.
        var mine = await Result(await patientPortal.Mine());
        Assert.Equal(200, mine.Status);
        AssertMarkersAbsent(mine.Body!.Value.GetRawText());
        var mineItems = mine.Body.Value.EnumerateArray().ToList();
        var patientKeys = new[]
        {
            "clinicId", "clinicName", "doctorId", "doctorName", "followUpId", "linkedAppointmentId",
            "recommendedAtUtc", "status"
        };
        foreach (var item in mineItems) Assert.Equal(patientKeys, PropertyNames(item));
        Assert.DoesNotContain(mineItems, x => x.GetProperty("followUpId").GetInt32() == outsiderFollowUp.Id);
        Assert.Contains(mineItems, x => x.GetProperty("followUpId").GetInt32() == otherClinicFollowUp.Id);
        var scheduledRow = mineItems.Single(x => x.GetProperty("followUpId").GetInt32() == firstFollowUp);
        Assert.Equal(FollowUpStates.Scheduled, scheduledRow.GetProperty("status").GetString());
        Assert.Equal(bookedApptId, scheduledRow.GetProperty("linkedAppointmentId").GetInt32());
        Assert.Equal("مركز كير الطبي", scheduledRow.GetProperty("clinicName").GetString());
        Assert.Equal("د. سارة أحمد", scheduledRow.GetProperty("doctorName").GetString());

        // Patient cannot see/book another patient's follow-up; scheduled is not re-bookable.
        Assert.Equal(404, (await Result(await patientPortal.Slots(outsiderFollowUp.Id))).Status);
        Assert.Equal(404, (await Result(await patientPortal.Book(outsiderFollowUp.Id,
            new DoctorFollowUpBookingDto(sessionId, startMinutes)))).Status);
        Assert.Equal(200, (await Result(await patientPortal.Slots(otherClinicFollowUp.Id))).Status);
        Assert.Equal(409, (await Result(await patientPortal.Slots(firstFollowUp))).Status);
        Assert.Equal(409, (await Result(await patientPortal.Book(firstFollowUp,
            new DoctorFollowUpBookingDto(sessionId, startMinutes)))).Status);

        // Patient self-books the second follow-up into a real slot, cash only, one winner.
        var patientSlots = await Result(await patientPortal.Slots(secondFollowUp, 7));
        Assert.Equal(200, patientSlots.Status);
        AssertMarkersAbsent(patientSlots.Body!.Value.GetRawText());
        var pslot = patientSlots.Body.Value.GetProperty("slots").EnumerateArray().First();
        var selfBooked = await Result(await patientPortal.Book(secondFollowUp,
            new DoctorFollowUpBookingDto(pslot.GetProperty("sessionId").GetInt32(), pslot.GetProperty("startMinutes").GetInt32())));
        Assert.Equal(200, selfBooked.Status);
        AssertMarkersAbsent(selfBooked.Body!.Value.GetRawText());
        Assert.Equal(FollowUpStates.Scheduled, selfBooked.Body.Value.GetProperty("status").GetString());
        var selfApptId = selfBooked.Body.Value.GetProperty("linkedAppointmentId").GetInt32();
        Assert.Equal(409, (await Result(await patientPortal.Book(secondFollowUp,
            new DoctorFollowUpBookingDto(pslot.GetProperty("sessionId").GetInt32(), pslot.GetProperty("startMinutes").GetInt32())))).Status);
        db.ChangeTracker.Clear();
        var selfAppt = await db.Appointments.AsNoTracking().SingleAsync(a => a.AppointmentID == selfApptId);
        Assert.Equal(PatientSelfId, selfAppt.PatientID);
        Assert.Equal(Doctor1, selfAppt.DoctorID);
        Assert.Equal(Clinic1, selfAppt.ClinicID);
        Assert.Equal(Lookup.Confirmed, selfAppt.BookingStatusID);
        Assert.Null(selfAppt.HoldExpiresAt);
        Assert.Equal(0, await db.Payments.CountAsync(p => p.AppointmentID == selfApptId));
        Assert.Contains(await db.AuditLogs.AsNoTracking().Where(a => a.Action == AuditActions.FollowUpBooked).ToListAsync(),
            a => a.EntityId == secondFollowUp.ToString() && a.DetailsJson!.Contains("\"method\":\"Cash\"", StringComparison.Ordinal));

        // Reception queue drops scheduled follow-ups and keeps only unscheduled work.
        var queueAfter = await Result(await reception.Queue());
        var remaining = queueAfter.Body!.Value.EnumerateArray().Select(x => x.GetProperty("followUpId").GetInt32()).ToList();
        Assert.DoesNotContain(firstFollowUp, remaining);
        Assert.DoesNotContain(secondFollowUp, remaining);
        Assert.Contains(outsiderFollowUp.Id, remaining);
    }

    [Fact]
    public async Task WrapUp_AttachesCase_FinalizesNote_CompletesMilestones_FulfillsAndChains_Atomically()
    {
        using var test = new TestDb();
        var db = test.Db;
        var clock = FixedClock();
        var today = CairoTime.Today;
        var date = today.AddDays(3);
        var appointmentId = await InsertAppointmentAsync(db, date, 9 * 60);
        var caseId = await CreateCaseVia(db, clock, appointmentId);
        var cases = Cases(db, clock);
        var visits = Visits(db, clock);

        var milestone = await Result(await cases.CreateMilestone(caseId,
            new MilestoneCreateRequest(MilestoneMarker, "wrap-up milestone", today.AddDays(7))));
        Assert.Equal(200, milestone.Status);
        var milestoneId = milestone.Body!.Value.GetProperty("milestoneId").GetInt32();
        var cancelledMilestone = await Result(await cases.CreateMilestone(caseId,
            new MilestoneCreateRequest("cancel " + MilestoneMarker, null, today.AddDays(8))));
        var cancelledId = cancelledMilestone.Body!.Value.GetProperty("milestoneId").GetInt32();
        Assert.Equal(200, (await Result(await cases.UpdateMilestone(caseId, cancelledId,
            new MilestoneUpdateRequest(Status: MilestoneStates.Cancelled)))).Status);

        // Book the follow-up now, producing the visit appointment that wrap-up will close out.
        var sessionId = await SessionId(db, date);
        var followUpId = await CreateFollowUpVia(db, clock, appointmentId, caseId, CairoDue(date, 8, 0),
            PlanMarker, new FollowUpBookNowRequest(sessionId, 10 * 60));
        db.ChangeTracker.Clear();
        var visitAppointmentId = await db.CareFollowUps.AsNoTracking().Where(f => f.Id == followUpId)
            .Select(f => f.BookedAppointmentId!.Value).SingleAsync();
        var visit = await db.Appointments.SingleAsync(a => a.AppointmentID == visitAppointmentId);
        visit.BookingStatusID = Lookup.Completed;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Draft note not yet attached to the case; wrap-up will attach and finalize it.
        await CreateDraftNoteVia(db, clock, visitAppointmentId, NoteMarker, null);
        var nextDate = today.AddDays(10);
        var nextSession = await SessionId(db, nextDate);
        var badSession = await SessionId(db, nextDate, Doctor3, Clinic1);

        // Atomic rollback #1: cancelled milestone is terminal -> nothing in the wrap-up may persist.
        var failingMilestone = await Result(await visits.WrapUp(visitAppointmentId, new VisitWrapUpRequest(
            CaseId: caseId, NoteBody: "Updated " + NoteMarker, NoteVersion: 1, FinalizeNote: true,
            CompleteMilestoneIds: new[] { milestoneId, cancelledId }, FulfillFollowUpId: followUpId,
            NextFollowUpDueAtUtc: CairoDue(nextDate, 10, 0), NextFollowUpPlan: NextPlanMarker,
            NextFollowUpBookNow: new FollowUpBookNowRequest(nextSession, 10 * 60))));
        Assert.Equal(409, failingMilestone.Status);
        Assert.Equal("milestone_terminal", failingMilestone.Body!.Value.GetProperty("error").GetString());
        db.ChangeTracker.Clear();
        var noteAfterFail = await db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.AppointmentId == visitAppointmentId);
        Assert.Equal(ClinicalNoteStates.Draft, noteAfterFail.Status);
        Assert.Equal(1, noteAfterFail.Version);
        Assert.Null(noteAfterFail.CareCaseId);
        Assert.Equal(MilestoneStates.Pending,
            (await db.CareCaseMilestones.AsNoTracking().SingleAsync(m => m.Id == milestoneId)).Status);
        Assert.Equal(FollowUpStates.Scheduled,
            (await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId)).Status);
        Assert.False(await db.CareFollowUps.AnyAsync(f => f.Plan == NextPlanMarker));
        Assert.False(await db.Appointments.AnyAsync(a => a.AppointmentDate == nextDate));

        // Atomic rollback #2: bad next slot (another doctor's session) rolls back finalize + fulfill too.
        var failingBook = await Result(await visits.WrapUp(visitAppointmentId, new VisitWrapUpRequest(
            CaseId: caseId, NoteVersion: 1, FinalizeNote: true, CompleteMilestoneIds: new[] { milestoneId },
            FulfillFollowUpId: followUpId, NextFollowUpDueAtUtc: CairoDue(nextDate, 10, 0),
            NextFollowUpPlan: NextPlanMarker, NextFollowUpBookNow: new FollowUpBookNowRequest(badSession, 10 * 60))));
        Assert.Equal(404, failingBook.Status);
        db.ChangeTracker.Clear();
        noteAfterFail = await db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.AppointmentId == visitAppointmentId);
        Assert.Equal(ClinicalNoteStates.Draft, noteAfterFail.Status);
        Assert.Equal(1, noteAfterFail.Version);
        Assert.Equal(MilestoneStates.Pending,
            (await db.CareCaseMilestones.AsNoTracking().SingleAsync(m => m.Id == milestoneId)).Status);
        Assert.Equal(FollowUpStates.Scheduled,
            (await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId)).Status);
        Assert.False(await db.CareFollowUps.AnyAsync(f => f.Plan == NextPlanMarker));

        // Successful atomic wrap-up: attach case, update+finalize note, complete milestone,
        // fulfill the linked follow-up and chain+book the next follow-up in one transaction.
        var ok = await Result(await visits.WrapUp(visitAppointmentId, new VisitWrapUpRequest(
            CaseId: caseId, NoteBody: "Updated " + NoteMarker, NoteVersion: 1, FinalizeNote: true,
            CompleteMilestoneIds: new[] { milestoneId }, FulfillFollowUpId: followUpId,
            NextFollowUpDueAtUtc: CairoDue(nextDate, 10, 0), NextFollowUpPlan: NextPlanMarker,
            NextFollowUpBookNow: new FollowUpBookNowRequest(nextSession, 10 * 60))));
        Assert.Equal(200, ok.Status);
        Assert.Equal(visitAppointmentId, ok.Body!.Value.GetProperty("appointmentId").GetInt32());
        Assert.Equal(caseId, ok.Body.Value.GetProperty("caseId").GetInt32());
        Assert.Equal(ClinicalNoteStates.Finalized, ok.Body.Value.GetProperty("note").GetProperty("status").GetString());
        Assert.Equal(3, ok.Body.Value.GetProperty("note").GetProperty("version").GetInt64());
        Assert.Contains(milestoneId, ok.Body.Value.GetProperty("completedMilestoneIds").EnumerateArray()
            .Select(x => x.GetInt32()));
        Assert.Equal(followUpId, ok.Body.Value.GetProperty("fulfilledFollowUpId").GetInt32());
        var nextJson = ok.Body.Value.GetProperty("nextFollowUp");
        Assert.Equal(FollowUpStates.Scheduled, nextJson.GetProperty("status").GetString());
        Assert.Equal(caseId, nextJson.GetProperty("caseId").GetInt32());
        Assert.Equal(NextPlanMarker, nextJson.GetProperty("plan").GetString());
        Assert.Equal(visitAppointmentId, nextJson.GetProperty("sourceAppointmentId").GetInt32());
        Assert.True(nextJson.GetProperty("bookedAppointmentId").GetInt32() > 0);
        var nextId = nextJson.GetProperty("id").GetInt32();

        db.ChangeTracker.Clear();
        var finalizedNote = await db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.AppointmentId == visitAppointmentId);
        Assert.Equal(ClinicalNoteStates.Finalized, finalizedNote.Status);
        Assert.Equal(caseId, finalizedNote.CareCaseId);
        Assert.Equal("Updated " + NoteMarker, finalizedNote.Body);
        Assert.Equal(3, finalizedNote.Version);
        Assert.Equal(MilestoneStates.Completed,
            (await db.CareCaseMilestones.AsNoTracking().SingleAsync(m => m.Id == milestoneId)).Status);
        Assert.Equal(MilestoneStates.Cancelled,
            (await db.CareCaseMilestones.AsNoTracking().SingleAsync(m => m.Id == cancelledId)).Status);
        Assert.Equal(FollowUpStates.Completed,
            (await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId)).Status);
        Assert.Contains(await db.CareFollowUpEvents.AsNoTracking().Where(e => e.CareFollowUpId == followUpId).ToListAsync(),
            e => e.EventType == "Fulfilled" && e.AppointmentId == visitAppointmentId);
        Assert.Contains(await db.CareFollowUpEvents.AsNoTracking().Where(e => e.CareFollowUpId == nextId).ToListAsync(),
            e => e.EventType == "Booked");
        Assert.Contains(await db.CareCaseEncounterLinks.AsNoTracking().ToListAsync(),
            l => l.CareCaseId == caseId && l.AppointmentId == visitAppointmentId);
        var nextApptId = nextJson.GetProperty("bookedAppointmentId").GetInt32();
        var nextAppt = await db.Appointments.AsNoTracking().SingleAsync(a => a.AppointmentID == nextApptId);
        Assert.Equal(PatientSelfId, nextAppt.PatientID);
        Assert.Equal(Doctor1, nextAppt.DoctorID);
        Assert.Equal(Clinic1, nextAppt.ClinicID);
        Assert.Equal(Lookup.Confirmed, nextAppt.BookingStatusID);
        Assert.Null(nextAppt.HoldExpiresAt);
        Assert.Equal(0, await db.Payments.CountAsync(p => p.AppointmentID == nextApptId));

        // Attaching an already finalized note during wrap-up uses an append-only link and never
        // mutates the finalized body/version; trying to edit it is rejected.
        var finalizedOnFirst = await CreateDraftNoteVia(db, clock, appointmentId, "First " + NoteMarker, null);
        await FinalizeNoteVia(db, clock, appointmentId);
        var finalizedBefore = await db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == finalizedOnFirst);
        var attach = await Result(await visits.WrapUp(appointmentId, new VisitWrapUpRequest(CaseId: caseId)));
        Assert.Equal(200, attach.Status);
        Assert.Equal(ClinicalNoteStates.Finalized, attach.Body!.Value.GetProperty("note").GetProperty("status").GetString());
        db.ChangeTracker.Clear();
        var finalizedAfter = await db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == finalizedOnFirst);
        Assert.Equal(finalizedBefore.Body, finalizedAfter.Body);
        Assert.Equal(finalizedBefore.Version, finalizedAfter.Version);
        Assert.Null(finalizedAfter.CareCaseId);
        Assert.True(await db.CareCaseNoteLinks.AsNoTracking().AnyAsync(l =>
            l.CareCaseId == caseId && l.ClinicalNoteId == finalizedOnFirst));
        var editFinalized = await Result(await visits.WrapUp(appointmentId, new VisitWrapUpRequest(
            CaseId: caseId, NoteBody: "tamper " + NoteMarker, NoteVersion: finalizedAfter.Version, FinalizeNote: true)));
        Assert.Equal(409, editFinalized.Status);
        Assert.Equal("note_finalized_use_addendum", editFinalized.Body!.Value.GetProperty("error").GetString());

        // Cross-doctor visit is a safe 404; another patient's case cannot be attached.
        Assert.Equal(404, (await Result(await Visits(db, clock, Doctor2UserId)
            .WrapUp(visitAppointmentId, new VisitWrapUpRequest()))).Status);
        var sonAppointment = await InsertAppointmentAsync(db, date, 12 * 60, patientId: PatientSonId);
        var sonCaseId = await CreateCaseVia(db, clock, sonAppointment, "Son case");
        Assert.Equal(404, (await Result(await visits.WrapUp(appointmentId,
            new VisitWrapUpRequest(CaseId: sonCaseId)))).Status);
        Assert.Equal(409, (await Result(await visits.WrapUp(appointmentId, new VisitWrapUpRequest(
            FulfillFollowUpId: followUpId)))).Status);

        // Audit rows remain code-only; no marker leaks into audit metadata.
        var auditRows = await db.AuditLogs.AsNoTracking().ToListAsync();
        Assert.Contains(auditRows, a => a.Action == AuditActions.FollowUpFulfilled);
        Assert.Contains(auditRows, a => a.Action == AuditActions.CareCaseLinked);
        Assert.All(auditRows, row => AssertMarkersAbsent(string.Join("|",
            row.Action, row.EntityType, row.EntityId, row.Outcome, row.DetailsJson)));
    }

    [Fact]
    public async Task ConcurrentPatientFollowUpBooking_AllowsExactlyOneWinner()
    {
        using var file = new FileTestDb();
        var clock = FixedClock();
        var today = CairoTime.Today;
        var date = today.AddDays(3);
        var now = clock.GetUtcNow().UtcDateTime;
        int followUpId, sessionId, caseId, sourceApptId;
        await using (var setup = file.NewContext())
        {
            sessionId = await setup.DoctorSessions
                .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date && s.IsActive)
                .Select(s => s.SessionID).FirstAsync();
            var appointment = new Appointment
            {
                DoctorID = Doctor1, ClinicID = Clinic1, PatientID = PatientSelfId, BookedByUserID = PatientUserId,
                BookingStatusID = Lookup.Confirmed, AppointmentDate = date, AppointmentTime = new TimeOnly(9, 0),
                DurationMinutes = 30, ConsultationPrice = 450m, QueueNumber = 1, SessionID = sessionId
            };
            setup.Appointments.Add(appointment);
            await setup.SaveChangesAsync();
            sourceApptId = appointment.AppointmentID;
            var careCase = new CareCase
            {
                PatientId = PatientSelfId, ClinicId = Clinic1, DoctorId = Doctor1, CreatedByUserId = DoctorUserId,
                Label = "concurrent case", SourceAppointmentId = sourceApptId, Priority = CareCasePriorities.Routine,
                Summary = SummaryMarker, OngoingPlan = PlanMarker, Status = CareCaseStates.Open, Version = 1,
                CreatedAtUtc = now, UpdatedAtUtc = now
            };
            setup.CareCases.Add(careCase);
            await setup.SaveChangesAsync();
            caseId = careCase.Id;
            var followUp = new CareFollowUp
            {
                CareCaseId = caseId, PatientId = PatientSelfId, ClinicId = Clinic1, DoctorId = Doctor1,
                SourceAppointmentId = sourceApptId, DueAtUtc = CairoTime.ToUtc(date, TimeOnly.MinValue),
                Plan = PlanMarker, Status = FollowUpStates.NeedsScheduling, CreatedByUserId = DoctorUserId,
                CreatedAtUtc = now, UpdatedAtUtc = now
            };
            setup.CareFollowUps.Add(followUp);
            await setup.SaveChangesAsync();
            followUpId = followUp.Id;
        }

        await using var dbA = file.NewContext();
        await using var dbB = file.NewContext();
        var controllerA = PatientPortal(dbA, clock);
        var controllerB = PatientPortal(dbB, clock);
        var results = await Task.WhenAll(
            Task.Run(async () => await Result(await controllerA.Book(followUpId, new DoctorFollowUpBookingDto(sessionId, 10 * 60)))),
            Task.Run(async () => await Result(await controllerB.Book(followUpId, new DoctorFollowUpBookingDto(sessionId, 10 * 60)))));
        var statuses = results.Select(r => r.Status).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { 200, 409 }, statuses);
        var winner = results.Single(r => r.Status == 200);
        var winnerApptId = winner.Body!.Value.GetProperty("linkedAppointmentId").GetInt32();

        await using var verify = file.NewContext();
        var stored = await verify.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId);
        Assert.Equal(FollowUpStates.Scheduled, stored.Status);
        Assert.Equal(winnerApptId, stored.BookedAppointmentId);
        var matching = await verify.Appointments.AsNoTracking()
            .Where(a => a.PatientID == PatientSelfId && a.DoctorID == Doctor1 && a.AppointmentDate == date &&
                a.AppointmentTime == new TimeOnly(10, 0) && Lookup.Occupying.Contains(a.BookingStatusID)).ToListAsync();
        var only = Assert.Single(matching);
        Assert.Equal(winnerApptId, only.AppointmentID);
        Assert.Equal(Lookup.Confirmed, only.BookingStatusID);
        Assert.Null(only.HoldExpiresAt);
        Assert.Equal(0, await verify.Payments.CountAsync(p => p.AppointmentID == winnerApptId));
        Assert.Equal(1, await verify.CareFollowUpEvents.CountAsync(e => e.CareFollowUpId == followUpId && e.EventType == "Booked"));
    }

    [Fact]
    public async Task AuditAllowlist_AcceptsRound7BCodeKeys_AndRejectsClinicalTextOrUnknownCodes()
    {
        using var test = new TestDb();
        var db = test.Db;
        var audit = new AuditService(db, user: null);
        audit.Record(AuditActions.CareCaseUpdated, "CareCase", "1", AuditOutcomes.Success,
            new Dictionary<string, object?>
            {
                ["careCaseId"] = 1, ["clinicId"] = 1, ["followUpId"] = 2, ["milestoneId"] = 3,
                ["version"] = 2, ["reopenCount"] = 1, ["previousStatus"] = CareCaseStates.Monitoring,
                ["newStatus"] = CareCaseStates.NeedsFollowUp,
                ["previousPriority"] = CareCasePriorities.Watch, ["newPriority"] = CareCasePriorities.PriorityFollowUp
            });
        await db.SaveChangesAsync();
        var row = await db.AuditLogs.AsNoTracking().SingleAsync();
        Assert.Contains("\"newPriority\":\"PriorityFollowUp\"", row.DetailsJson);
        Assert.Contains("\"reopenCount\":1", row.DetailsJson);

        // Free-text values and clinical-looking keys are rejected.
        Assert.Throws<ArgumentException>(() => audit.Record(AuditActions.CareCaseUpdated, "CareCase", "1",
            AuditOutcomes.Success, new Dictionary<string, object?> { ["newStatus"] = OutcomeMarker }));
        Assert.Throws<ArgumentException>(() => audit.Record(AuditActions.CareCaseUpdated, "CareCase", "1",
            AuditOutcomes.Success, new Dictionary<string, object?> { ["newPriority"] = "Emergency" }));
        Assert.Throws<ArgumentException>(() => audit.Record(AuditActions.CareCaseUpdated, "CareCase", "1",
            AuditOutcomes.Success, new Dictionary<string, object?> { ["noteBody"] = NoteMarker }));
        Assert.Throws<ArgumentException>(() => audit.Record(AuditActions.CareCaseUpdated, "CareCase", "1",
            AuditOutcomes.Success, new Dictionary<string, object?> { ["summary"] = SummaryMarker }));
        Assert.Throws<ArgumentException>(() => audit.Record(AuditActions.CareCaseUpdated, "CareCase", "1",
            AuditOutcomes.Success, new Dictionary<string, object?> { ["newStatus"] = "NeedsRescheduling" + " " + NoteMarker }));
        // None of the rejected records were queued.
        Assert.Equal(1, await db.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task HttpHost_Round7B_Handoffs_Boundaries_Privacy_And_RealtimePayloads()
    {
        using var file = new FileTestDb();
        var capture = new Round7BLogCapture();
        var clock = FixedClock();
        var today = CairoTime.Today;
        int todayAppointmentId, sessionId;
        await using (var db = file.NewContext())
        {
            var session = await db.DoctorSessions
                .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == today && s.IsActive)
                .OrderBy(s => s.SessionID).FirstAsync();
            sessionId = session.SessionID;
            var appointment = new Appointment
            {
                DoctorID = Doctor1, ClinicID = Clinic1, PatientID = PatientSelfId, BookedByUserID = PatientUserId,
                BookingStatusID = Lookup.Confirmed, AppointmentDate = session.SessionDate,
                AppointmentTime = new TimeOnly(9, 0), DurationMinutes = 30, ConsultationPrice = 450m,
                QueueNumber = 901, SessionID = sessionId
            };
            db.Appointments.Add(appointment);
            await db.SaveChangesAsync();
            todayAppointmentId = appointment.AppointmentID;
        }

        await using var host = await NotificationTestHost.StartAsync(file, clock: clock, enabled: false, jobs: false,
            configureServices: services => services.AddLogging(b => b.AddProvider(capture)));
        var patientToken = await host.LoginAsync("patient@ehgezly.local");
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var adminToken = await host.LoginAsync("admin@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");
        var doctor2Token = await host.LoginAsync("ahmed.khaled@ehgezly.local");

        // Anonymous and wrong-role requests are rejected on every new Round 7B surface.
        foreach (var path in new[]
        {
            "/api/doctor-workspace/cases", "/api/doctor-workspace/follow-ups/presets",
            "/api/doctor-workspace/patients/1/brief", "/api/reception/follow-ups",
            "/api/patients/me/follow-ups"
        })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(host, HttpMethod.Get, path)).Status);
        }
        foreach (var token in new[] { patientToken, receptionToken, adminToken })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host, HttpMethod.Get,
                "/api/doctor-workspace/cases", token)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host, HttpMethod.Get,
                "/api/doctor-workspace/follow-ups/presets", token)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host, HttpMethod.Get,
                "/api/doctor-workspace/patients/1/brief", token)).Status);
        }
        foreach (var token in new[] { receptionToken, adminToken })
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host, HttpMethod.Get,
                "/api/patients/me/follow-ups", token)).Status);
        foreach (var token in new[] { doctorToken, patientToken, adminToken })
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host, HttpMethod.Get,
                "/api/reception/follow-ups", token)).Status);

        // Doctor creates structured case, finalized note + addendum, milestone and follow-up.
        var draft = await OkAsync(host, HttpMethod.Put,
            $"/api/doctor-workspace/appointments/{todayAppointmentId}/note", doctorToken,
            new { body = NoteMarker, version = 0 });
        var finalized = await OkAsync(host, HttpMethod.Post,
            $"/api/doctor-workspace/appointments/{todayAppointmentId}/note/finalize", doctorToken,
            new { version = draft.GetProperty("version").GetInt64() });
        Assert.Equal("Finalized", finalized.GetProperty("status").GetString());
        await OkAsync(host, HttpMethod.Post,
            $"/api/doctor-workspace/appointments/{todayAppointmentId}/note/addenda", doctorToken,
            new { body = AddendumMarker });
        var caseJson = await OkAsync(host, HttpMethod.Post, "/api/doctor-workspace/cases", doctorToken,
            new { appointmentId = todayAppointmentId, label = CaseMarker, priority = "Watch", summary = SummaryMarker, ongoingPlan = PlanMarker });
        var caseId = caseJson.GetProperty("caseId").GetInt32();
        Assert.Equal("Watch", caseJson.GetProperty("priority").GetString());
        var milestone = await OkAsync(host, HttpMethod.Post, $"/api/doctor-workspace/cases/{caseId}/milestones",
            doctorToken, new { title = MilestoneMarker, description = DescriptionMarker, targetDate = today.AddDays(5).ToString("yyyy-MM-dd") });
        Assert.Equal("Pending", milestone.GetProperty("status").GetString());
        var dueDate = today.AddDays(3);
        var followUp = await OkAsync(host, HttpMethod.Post, "/api/doctor-workspace/follow-ups", doctorToken,
            new { appointmentId = todayAppointmentId, caseId, dueAtUtc = CairoDue(dueDate, 0, 0), plan = PlanMarker });
        var firstFollowUpId = followUp.GetProperty("id").GetInt32();
        var secondFollowUp = await OkAsync(host, HttpMethod.Post, "/api/doctor-workspace/follow-ups", doctorToken,
            new { appointmentId = todayAppointmentId, caseId, dueAtUtc = CairoDue(dueDate.AddDays(1), 0, 0), plan = "second " + PlanMarker });
        var secondFollowUpId = secondFollowUp.GetProperty("id").GetInt32();

        // Doctor 2 gets safe 404s for another doctor's case/thread.
        var (d2CaseStatus, d2CaseBody) = await SendAsync(host, HttpMethod.Get,
            $"/api/doctor-workspace/cases/{caseId}", doctor2Token);
        Assert.Equal(HttpStatusCode.NotFound, d2CaseStatus);
        Assert.Equal("case_not_found", d2CaseBody.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(host, HttpMethod.Get,
            "/api/doctor-workspace/cases?clinicId=2", doctorToken)).Status);
        var doctorList = await OkAsync(host, HttpMethod.Get, "/api/doctor-workspace/cases?status=Open", doctorToken);
        Assert.Contains(doctorList.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("caseId").GetInt32() == caseId && x.GetProperty("pendingMilestoneCount").GetInt32() == 1);
        var brief = await OkAsync(host, HttpMethod.Get, "/api/doctor-workspace/patients/1/brief", doctorToken);
        Assert.Equal(caseId, brief.GetProperty("activeCases")[0].GetProperty("caseId").GetInt32());
        Assert.Contains(CaseMarker, (await OkAsync(host, HttpMethod.Get, "/api/doctor-workspace/overview", doctorToken)).GetRawText());

        // Reception queue: exact scheduling-only keys, clinic-scoped, never clinical content.
        var receptionQueue = await OkAsync(host, HttpMethod.Get, "/api/reception/follow-ups", receptionToken);
        AssertMarkersAbsent(receptionQueue.GetRawText());
        var queued = receptionQueue.EnumerateArray().ToList();
        Assert.Equal(2, queued.Count);
        var receptionKeys = new[]
        {
            "clinicId", "doctorId", "doctorName", "followUpId", "linkedAppointmentId", "patientId",
            "patientName", "patientPhone", "recommendedAtUtc", "status"
        };
        foreach (var item in queued) Assert.Equal(receptionKeys, PropertyNames(item));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(host, HttpMethod.Get,
            "/api/reception/follow-ups?clinicId=2", receptionToken)).Status);
        var receptionSlots = await OkAsync(host, HttpMethod.Get,
            $"/api/reception/follow-ups/{firstFollowUpId}/slots?days=7", receptionToken);
        AssertMarkersAbsent(receptionSlots.GetRawText());
        var slot = receptionSlots.GetProperty("slots").EnumerateArray().First();
        var booked = await OkAsync(host, HttpMethod.Post, $"/api/reception/follow-ups/{firstFollowUpId}/book",
            receptionToken, new { sessionId = slot.GetProperty("sessionId").GetInt32(), startMinutes = slot.GetProperty("startMinutes").GetInt32() });
        AssertMarkersAbsent(booked.GetRawText());
        Assert.Equal("Scheduled", booked.GetProperty("status").GetString());
        var bookedApptId = booked.GetProperty("linkedAppointmentId").GetInt32();
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(host, HttpMethod.Post,
            $"/api/reception/follow-ups/{firstFollowUpId}/book", receptionToken,
            new { sessionId = slot.GetProperty("sessionId").GetInt32(), startMinutes = slot.GetProperty("startMinutes").GetInt32() })).Status);

        // Patient portal: only own open follow-ups with scheduling-only keys; cannot reach others.
        var mine = await OkAsync(host, HttpMethod.Get, "/api/patients/me/follow-ups", patientToken);
        AssertMarkersAbsent(mine.GetRawText());
        var mineItems = mine.EnumerateArray().ToList();
        Assert.Equal(2, mineItems.Count);
        var patientKeys = new[]
        {
            "clinicId", "clinicName", "doctorId", "doctorName", "followUpId", "linkedAppointmentId",
            "recommendedAtUtc", "status"
        };
        foreach (var item in mineItems) Assert.Equal(patientKeys, PropertyNames(item));
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(host, HttpMethod.Post,
            $"/api/patients/me/follow-ups/{firstFollowUpId}/book", patientToken,
            new { sessionId = slot.GetProperty("sessionId").GetInt32(), startMinutes = slot.GetProperty("startMinutes").GetInt32() })).Status);
        var patientSlots = await OkAsync(host, HttpMethod.Get,
            $"/api/patients/me/follow-ups/{secondFollowUpId}/slots?days=7", patientToken);
        AssertMarkersAbsent(patientSlots.GetRawText());
        var pslot = patientSlots.GetProperty("slots").EnumerateArray().First();
        var selfBooked = await OkAsync(host, HttpMethod.Post,
            $"/api/patients/me/follow-ups/{secondFollowUpId}/book", patientToken,
            new { sessionId = pslot.GetProperty("sessionId").GetInt32(), startMinutes = pslot.GetProperty("startMinutes").GetInt32() });
        AssertMarkersAbsent(selfBooked.GetRawText());
        Assert.Equal("Scheduled", selfBooked.GetProperty("status").GetString());
        var selfBookedApptId = selfBooked.GetProperty("linkedAppointmentId").GetInt32();

        // Cash-only follow-up bookings: confirmed, no online hold, no payment row.
        await host.DbAsync(async db =>
        {
            foreach (var id in new[] { bookedApptId, selfBookedApptId })
            {
                var appt = await db.Appointments.AsNoTracking().SingleAsync(a => a.AppointmentID == id);
                Assert.Equal(PatientSelfId, appt.PatientID);
                Assert.Equal(Doctor1, appt.DoctorID);
                Assert.Equal(Clinic1, appt.ClinicID);
                Assert.Equal(Lookup.Confirmed, appt.BookingStatusID);
                Assert.Null(appt.HoldExpiresAt);
                Assert.Equal(0, await db.Payments.CountAsync(p => p.AppointmentID == id));
            }
            Assert.Equal(0, await db.Payments.CountAsync());
            // Outbox/notification rows never carry clinical markers.
            foreach (var n in await db.Notifications.AsNoTracking().ToListAsync())
                AssertMarkersAbsent(string.Join("|", n.Title, n.Body));
            foreach (var o in await db.NotificationOutbox.AsNoTracking().ToListAsync())
                AssertMarkersAbsent(string.Join("|", o.EventType, o.TemplateKey, o.PayloadJson, o.DeduplicationKey));
            Assert.Contains(await db.AuditLogs.AsNoTracking().Where(a => a.Action == AuditActions.FollowUpBooked).ToListAsync(),
                a => a.DetailsJson!.Contains("\"method\":\"Cash\"", StringComparison.Ordinal));
        });

        // Appointment queues, notifications and admin audit views stay marker-free.
        foreach (var token in new[] { doctorToken, patientToken, receptionToken })
            AssertMarkersAbsent((await OkAsync(host, HttpMethod.Get, "/api/appointments", token)).GetRawText());
        AssertMarkersAbsent((await OkAsync(host, HttpMethod.Get, "/api/notifications", patientToken)).GetRawText());
        var auditView = await SendAsync(host, HttpMethod.Get, "/api/admin/audit-logs", adminToken);
        Assert.Equal(HttpStatusCode.OK, auditView.Status);
        AssertMarkersAbsent(auditView.Body.GetRawText());

        // Queue check-in + display snapshot + SignalR snapshots/events never include clinical content.
        await OkAsync(host, HttpMethod.Post, $"/api/appointments/{todayAppointmentId}/status", receptionToken,
            new { status = "CheckedIn" });
        foreach (var token in new[] { doctorToken, receptionToken })
            AssertMarkersAbsent((await OkAsync(host, HttpMethod.Get, $"/api/queues/sessions/{sessionId}", token)).GetRawText());
        AssertMarkersAbsent((await OkAsync(host, HttpMethod.Get,
            $"/api/queues/appointments/{todayAppointmentId}", patientToken)).GetRawText());
        var pairing = await OkAsync(host, HttpMethod.Post,
            $"/api/queues/sessions/{sessionId}/display-pairing", receptionToken,
            new { label = "Synthetic display", roomLabel = "Room 1" });
        var paired = await OkAsync(host, HttpMethod.Post, "/api/display/pair",
            body: new { code = pairing.GetProperty("code").GetString() });
        var displayToken = paired.GetProperty("token").GetString()!;
        var (displayStatus, display) = await SendAsync(host, HttpMethod.Get, "/api/display/snapshot", displayToken);
        if (displayStatus == HttpStatusCode.OK) AssertMarkersAbsent(display.GetRawText());
        var staffEvents = Channel.CreateUnbounded<JsonElement>();
        var staff = BuildHub(host, doctorToken);
        var patientHub = BuildHub(host, patientToken);
        staff.On<JsonElement>(QueueRealtimeEvents.StaffUpdated, p => staffEvents.Writer.TryWrite(p.Clone()));
        try
        {
            await staff.StartAsync();
            await patientHub.StartAsync();
            AssertMarkersAbsent((await staff.InvokeAsync<JsonElement>("SubscribeSession", sessionId)).GetRawText());
            AssertMarkersAbsent((await patientHub.InvokeAsync<JsonElement>("SubscribeAppointment", todayAppointmentId)).GetRawText());
            await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/call-next", doctorToken);
            using var timeout = new CancellationTokenSource(10000);
            AssertMarkersAbsent((await staffEvents.Reader.ReadAsync(timeout.Token)).GetRawText());
        }
        finally
        {
            await StopSafeAsync(staff);
            await StopSafeAsync(patientHub);
        }

        await host.DbAsync(async db =>
        {
            foreach (var row in await db.AuditLogs.AsNoTracking().ToListAsync())
                AssertMarkersAbsent(string.Join("|", row.Action, row.EntityType, row.EntityId, row.Outcome, row.DetailsJson));
        });
        Assert.All(capture.Lines, line => AssertMarkersAbsent(line));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(NotificationTestHost host,
        HttpMethod method, string url, string? token = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode,
            string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<JsonElement> OkAsync(NotificationTestHost host, HttpMethod method, string url,
        string? token = null, object? body = null)
    {
        var (status, data) = await SendAsync(host, method, url, token, body);
        Assert.True(status == HttpStatusCode.OK, $"{method} {url} -> {(int)status}: {data}");
        return data;
    }

    private static HubConnection BuildHub(NotificationTestHost host, string? token)
    {
        var url = new Uri(host.Client.BaseAddress!, "/hubs/queue").ToString();
        return new HubConnectionBuilder()
            .WithUrl(url, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult(token);
                options.HttpMessageHandlerFactory = _ => new HttpClientHandler { UseProxy = false };
            })
            .ConfigureLogging(logging => logging.ClearProviders())
            .Build();
    }

    private static async Task StopSafeAsync(HubConnection connection)
    {
        try { if (connection.State != HubConnectionState.Disconnected) await connection.StopAsync(); }
        catch { /* disposable test cleanup */ }
    }

    private sealed class Round7BLogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }
        private sealed class Logger(Round7BLogCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                owner.Lines.Enqueue(formatter(state, exception) + " " + exception);
        }
    }
}

public sealed class LegacySessionRow
{
    public int SessionID { get; set; }
    public string SessionDate { get; set; } = "";
}
