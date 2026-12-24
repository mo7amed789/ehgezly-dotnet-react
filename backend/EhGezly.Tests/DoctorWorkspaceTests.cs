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
using Microsoft.AspNetCore.Http;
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

public sealed class DoctorWorkspaceTests
{
    private const int Doctor2Id = 2, Doctor2UserId = 5, Doctor3UserId = 6, Clinic2 = 2;
    private const string NoteMarker = "NOTE-MARKER-7A ملاحظة سريرية 🩺";
    private const string AddendumMarker = "ADDENDUM-MARKER-7A تصحيح";
    private const string CaseMarker = "CASE-LABEL-MARKER-7A حالة";
    private const string PlanMarker = "PLAN-MARKER-7A خطة";
    private static readonly string[] MarkerTokens =
    {
        "NOTE-MARKER-7A", "ADDENDUM-MARKER-7A", "CASE-LABEL-MARKER-7A", "PLAN-MARKER-7A"
    };

    private static async Task<int> SessionId(AppDbContext db, DateOnly date,
        int doctorId = Doctor1, int clinicId = Clinic1) => await db.DoctorSessions
        .Where(s => s.DoctorID == doctorId && s.ClinicID == clinicId && s.SessionDate == date && s.IsActive)
        .Select(s => s.SessionID).FirstAsync();

    private static async Task<int> BookAsync(AppDbContext db, DateOnly date, int startMinutes,
        int doctorId = Doctor1, int clinicId = Clinic1, int patientId = PatientSelfId,
        int patientUserId = PatientUserId)
    {
        var sessionId = await SessionId(db, date, doctorId, clinicId);
        var (status, json) = await Result(await Appointments(db, patientUserId, "Patient").Book(
            new BookDto { SessionID = sessionId, StartMinutes = startMinutes, PatientID = patientId }));
        Assert.Equal(200, status);
        var id = json!.Value.GetProperty("id").GetInt32();
        // Clinical writes require a met encounter (B-40); chart reading also
        // allows a standing Confirmed booking (B-11 revised). Simulate check-in
        // so workspace write flows operate on a real encounter.
        var appt = await db.Appointments.FirstAsync(a => a.AppointmentID == id);
        appt.BookingStatusID = Lookup.CheckedIn;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return id;
    }

    private static DateTimeOffset CairoDue(DateOnly date, int hour, int minute) =>
        new(DateTime.SpecifyKind(CairoTime.ToUtc(date, new TimeOnly(hour, minute)), DateTimeKind.Utc));

    private static DoctorWorkspaceController Doctor(AppDbContext db, TimeProvider? clock = null,
        int userId = DoctorUserId) =>
        As(new DoctorWorkspaceController(db, clock ?? TimeProvider.System), userId, "Doctor");

    private static AppointmentsController DoctorAppointments(AppDbContext db, TimeProvider clock) =>
        As(new AppointmentsController(db, null, null, clock), DoctorUserId, "Doctor");

    private static void Clear(AppDbContext db) => db.ChangeTracker.Clear();

    [Fact]
    public async Task DoctorAuthorization_RequiresOwnEncounter_AndKeepsClinicsAndDoctorsIsolated()
    {
        using var test = new TestDb();
        var db = test.Db;
        var date = CairoTime.Today.AddDays(1);
        var ownAppointment = await BookAsync(db, date, 9 * 60, Doctor1, Clinic1, PatientSelfId);
        var ownAppointment2 = await BookAsync(db, date, 10 * 60, Doctor3, Clinic1, PatientSelfId);
        var otherClinicAppointment = await BookAsync(db, date, 11 * 60, Doctor2Id, Clinic2, PatientSelfId);

        var doctor1 = Doctor(db);
        var timeline = await Result(await doctor1.Timeline(PatientSelfId));
        Assert.Equal(200, timeline.Status);
        var encounters = timeline.Body!.Value.GetProperty("encounters").EnumerateArray()
            .Select(x => x.GetProperty("appointmentId").GetInt32()).ToList();
        Assert.Contains(ownAppointment, encounters);
        Assert.DoesNotContain(otherClinicAppointment, encounters);
        Assert.DoesNotContain(ownAppointment2, encounters);

        // No encounter with this patient: patient id alone is not a grant.
        Assert.Equal(404, (await Result(await doctor1.Timeline(PatientSonId))).Status);
        Assert.Equal(404, (await Result(await doctor1.Timeline(999_999))).Status);

        // A Doctor-role user with no active Doctor record gets a safe not-found.
        var ghost = Doctor(db, null, PatientUserId);
        Assert.Equal(404, (await Result(await ghost.Overview())).Status);
        Assert.Equal(404, (await Result(await ghost.Timeline(PatientSelfId))).Status);

        // Another doctor in another clinic sees only their own encounter, never clinic 1 data.
        var doctor2 = Doctor(db, null, Doctor2UserId);
        var t2 = await Result(await doctor2.Timeline(PatientSelfId));
        Assert.Equal(200, t2.Status);
        var encounters2 = t2.Body!.Value.GetProperty("encounters").EnumerateArray()
            .Select(x => x.GetProperty("appointmentId").GetInt32()).ToList();
        Assert.Equal(new[] { otherClinicAppointment }, encounters2);
        Assert.Empty(t2.Body.Value.GetProperty("notes").EnumerateArray());

        // Cross-clinic and cross-doctor mutations are rejected as not found.
        Assert.Equal(404, (await Result(await doctor1.SaveDraft(otherClinicAppointment,
            new ClinicalNoteDraftRequest(NoteMarker, 0)))).Status);
        Assert.Equal(404, (await Result(await doctor2.SaveDraft(ownAppointment,
            new ClinicalNoteDraftRequest(NoteMarker, 0)))).Status);
        Assert.Equal(404, (await Result(await doctor2.CreateCase(
            new CareCaseCreateRequest(ownAppointment, CaseMarker)))).Status);
        Assert.Equal(404, (await Result(await doctor2.CreateFollowUp(new CareFollowUpCreateRequest(
            ownAppointment, null, DateTimeOffset.UtcNow.AddDays(3), PlanMarker)))).Status);

        // Doctor 1 writes a note/case/follow-up; Doctor 3 (same patient, same clinic) sees none of it.
        var saved = await Result(await doctor1.SaveDraft(ownAppointment,
            new ClinicalNoteDraftRequest(NoteMarker, 0)));
        Assert.Equal(200, saved.Status);
        var caseSaved = await Result(await doctor1.CreateCase(new CareCaseCreateRequest(ownAppointment, CaseMarker)));
        Assert.Equal(200, caseSaved.Status);
        var followSaved = await Result(await doctor1.CreateFollowUp(new CareFollowUpCreateRequest(
            ownAppointment, caseSaved.Body!.Value.GetProperty("caseId").GetInt32(),
            CairoDue(CairoTime.Today.AddDays(3), 10, 0), PlanMarker)));
        Assert.Equal(200, followSaved.Status);
        var followId = followSaved.Body!.Value.GetProperty("id").GetInt32();
        var dueDate = CairoTime.Today.AddDays(3);
        var doctor2Session = await SessionId(db, dueDate, Doctor2Id, Clinic2);
        var crossBook = await Result(await As(new AppointmentsController(db), Doctor2UserId, "Doctor")
            .BookFollowUp(followId, new DoctorFollowUpBookingDto(doctor2Session, 10 * 60)));
        Assert.Equal(404, crossBook.Status);

        var doctor3 = Doctor(db, null, Doctor3UserId);
        Clear(db);
        var t3 = await Result(await doctor3.Timeline(PatientSelfId));
        Assert.Equal(200, t3.Status);
        Assert.Contains(ownAppointment2, t3.Body!.Value.GetProperty("encounters").EnumerateArray()
            .Select(x => x.GetProperty("appointmentId").GetInt32()));
        Assert.Empty(t3.Body.Value.GetProperty("notes").EnumerateArray());
        Assert.Empty(t3.Body.Value.GetProperty("cases").EnumerateArray());
        Assert.Empty(t3.Body.Value.GetProperty("followUps").EnumerateArray());
        // Doctor 3 cannot finalize, add addenda to, or alter Doctor 1's encounter records.
        Clear(db);
        Assert.Equal(404, (await Result(await doctor3.FinalizeNote(ownAppointment, new VersionRequest(1)))).Status);
        Clear(db);
        Assert.Equal(404, (await Result(await doctor3.Addendum(ownAppointment,
            new ClinicalNoteAddendumRequest(AddendumMarker)))).Status);
        Clear(db);
        Assert.Equal(404, (await Result(await doctor3.ChangeFollowUp(
            followSaved.Body.Value.GetProperty("id").GetInt32(), new FollowUpStatusRequest(FollowUpStates.Cancelled)))).Status);
        Clear(db);
        Assert.Equal(404, (await Result(await doctor3.CloseCase(caseSaved.Body.Value.GetProperty("caseId").GetInt32()))).Status);

        // Doctor 1 still sees only their own records.
        Clear(db);
        var t1 = await Result(await doctor1.Timeline(PatientSelfId));
        Assert.Single(t1.Body!.Value.GetProperty("notes").EnumerateArray());
        Assert.Single(t1.Body.Value.GetProperty("cases").EnumerateArray());
        Assert.Single(t1.Body.Value.GetProperty("followUps").EnumerateArray());
        Assert.Equal(NoteMarker, t1.Body!.Value.GetProperty("notes")[0].GetProperty("body").GetString());
    }

    [Fact]
    public async Task ChartRead_ConfirmedBookingGrantsReview_ButWritesStillNeedCheckIn()
    {
        using var test = new TestDb();
        var db = test.Db;
        var date = CairoTime.Today.AddDays(1);
        var sessionId = await SessionId(db, date);
        var (bookStatus, bookJson) = await Result(await Appointments(db, PatientUserId, "Patient").Book(
            new BookDto { SessionID = sessionId, StartMinutes = 9 * 60, PatientID = PatientSelfId }));
        Assert.Equal(200, bookStatus);
        var appointmentId = bookJson!.Value.GetProperty("id").GetInt32();
        Clear(db);
        Assert.Equal(Lookup.Confirmed,
            await db.Appointments.Where(a => a.AppointmentID == appointmentId)
                .Select(a => a.BookingStatusID).SingleAsync());

        // The booked doctor can review the chart and pre-visit brief before check-in,
        // and the upcoming confirmed booking shows in the timeline encounters.
        var doctor1 = Doctor(db);
        var timeline = await Result(await doctor1.Timeline(PatientSelfId));
        Assert.Equal(200, timeline.Status);
        var encounter = timeline.Body!.Value.GetProperty("encounters").EnumerateArray()
            .Single(x => x.GetProperty("appointmentId").GetInt32() == appointmentId);
        Assert.Equal("Confirmed", encounter.GetProperty("status").GetString());
        var brief = await Result(await As(new DoctorVisitController(db, TimeProvider.System),
            DoctorUserId, "Doctor").Brief(PatientSelfId));
        Assert.Equal(200, brief.Status);

        // Writing a clinical note before check-in stays rejected (B-40).
        Clear(db);
        var write = await Result(await doctor1.SaveDraft(appointmentId,
            new ClinicalNoteDraftRequest(NoteMarker, 0)));
        Assert.Equal(409, write.Status);
        Assert.Equal("encounter_not_writable", write.Body!.Value.GetProperty("error").GetString());

        // Another doctor with no booking/encounter with this patient stays rejected.
        Clear(db);
        Assert.Equal(404, (await Result(await Doctor(db, null, Doctor2UserId).Timeline(PatientSelfId))).Status);
        Assert.Equal(404, (await Result(await As(new DoctorVisitController(db, TimeProvider.System),
            Doctor2UserId, "Doctor").Brief(PatientSelfId))).Status);
    }

    [Fact]
    public async Task ChartRead_PastConfirmedNoShowAloneGrantsNothing()
    {
        using var test = new TestDb();
        var db = test.Db;
        var date = CairoTime.Today.AddDays(1);
        var sessionId = await SessionId(db, date);
        var (bookStatus, bookJson) = await Result(await Appointments(db, PatientUserId, "Patient").Book(
            new BookDto { SessionID = sessionId, StartMinutes = 9 * 60, PatientID = PatientSelfId }));
        Assert.Equal(200, bookStatus);
        var appointmentId = bookJson!.Value.GetProperty("id").GetInt32();
        // The appointment day passed while still Confirmed (patient never showed).
        var appt = await db.Appointments.FirstAsync(a => a.AppointmentID == appointmentId);
        appt.AppointmentDate = CairoTime.Today.AddDays(-1);
        await db.SaveChangesAsync();
        Clear(db);

        Assert.Equal(404, (await Result(await Doctor(db).Timeline(PatientSelfId))).Status);
        Assert.Equal(404, (await Result(await As(new DoctorVisitController(db, TimeProvider.System),
            DoctorUserId, "Doctor").Brief(PatientSelfId))).Status);
    }

    [Fact]
    public async Task DraftLifecycle_ArabicUnicode_ConcurrentEdits_FinalizationAddenda_AndSanitizedAudit()
    {
        using var file = new FileTestDb();
        var date = CairoTime.Today.AddDays(2);
        int appointmentId;
        await using (var seed = file.NewContext())
        {
            appointmentId = await BookAsync(seed, date, 9 * 60);
        }

        var clock = new TestUtcClock(DateTimeOffset.UtcNow);

        await using (var c1 = file.NewContext())
        {
            var doctor = Doctor(c1, clock);
            var created = await Result(await doctor.SaveDraft(appointmentId,
                new ClinicalNoteDraftRequest(NoteMarker, 0)));
            Assert.Equal(200, created.Status);
            Assert.Equal(1, created.Body!.Value.GetProperty("version").GetInt64());
            Assert.Equal(NoteMarker, created.Body.Value.GetProperty("body").GetString());
            Assert.Equal("Draft", created.Body.Value.GetProperty("status").GetString());
        }

        // Stale version is rejected and never echoes note content in the error.
        await using (var stale = file.NewContext())
        {
            var err = await Result(await Doctor(stale, clock).SaveDraft(appointmentId,
                new ClinicalNoteDraftRequest("stale overwrite " + NoteMarker, 0)));
            Assert.Equal(409, err.Status);
            Assert.Equal("note_version_conflict", err.Body!.Value.GetProperty("error").GetString());
            AssertMarkersAbsent(err.Body.Value.GetRawText());
        }

        // Two doctors' sessions edit the same draft at version 1 at the same time: exactly one wins.
        string winningBody;
        await using (var firstCtx = file.NewContext())
        await using (var secondCtx = file.NewContext())
        {
            var first = Doctor(firstCtx, clock).SaveDraft(appointmentId,
                new ClinicalNoteDraftRequest("first concurrent edit", 1));
            var second = Doctor(secondCtx, clock).SaveDraft(appointmentId,
                new ClinicalNoteDraftRequest("second concurrent edit", 1));
            var results = await Task.WhenAll(first, second);
            var statuses = results.Select(r => (r as ObjectResult)?.StatusCode ?? 200).OrderBy(x => x).ToArray();
            Assert.Equal(new[] { 200, 409 }, statuses);
            var winner = results.Single(r => r is ObjectResult o && o.StatusCode == 200) as ObjectResult;
            var winnerJson = JsonSerializer.Serialize(winner!.Value,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            winningBody = JsonDocument.Parse(winnerJson).RootElement.GetProperty("body").GetString()!;
        }

        long currentVersion;
        await using (var verify = file.NewContext())
        {
            var note = await verify.ClinicalNotes.SingleAsync(n => n.AppointmentId == appointmentId);
            Assert.Equal(2, note.Version);
            Assert.Equal(winningBody, note.Body);
            currentVersion = note.Version;
        }

        // A draft can be edited with its current version, but addenda require a finalized note.
        await using (var c2 = file.NewContext())
        {
            var doctor = Doctor(c2, clock);
            Assert.Equal(409, (await Result(await doctor.Addendum(appointmentId,
                new ClinicalNoteAddendumRequest("premature addendum")))).Status);
            var edit = await Result(await doctor.SaveDraft(appointmentId,
                new ClinicalNoteDraftRequest(NoteMarker + " v3", currentVersion)));
            Assert.Equal(200, edit.Status);
            currentVersion = edit.Body!.Value.GetProperty("version").GetInt64();
            Assert.Equal(3, currentVersion);

            Assert.Equal(409, (await Result(await doctor.FinalizeNote(appointmentId,
                new VersionRequest(currentVersion - 1)))).Status);
            var finalized = await Result(await doctor.FinalizeNote(appointmentId, new VersionRequest(currentVersion)));
            Assert.Equal(200, finalized.Status);
            Assert.Equal("Finalized", finalized.Body!.Value.GetProperty("status").GetString());
            currentVersion = finalized.Body.Value.GetProperty("version").GetInt64();

            // Finalized notes cannot be rewritten or re-finalized.
            Assert.Equal(409, (await Result(await doctor.SaveDraft(appointmentId,
                new ClinicalNoteDraftRequest("rewrite finalized", currentVersion)))).Status);
            Assert.Equal(409, (await Result(await doctor.FinalizeNote(appointmentId,
                new VersionRequest(currentVersion)))).Status);

            clock.Advance(TimeSpan.FromMinutes(5));
            var firstAddendum = await Result(await doctor.Addendum(appointmentId,
                new ClinicalNoteAddendumRequest(AddendumMarker + " 1")));
            Assert.Equal(200, firstAddendum.Status);
            clock.Advance(TimeSpan.FromMinutes(5));
            var secondAddendum = await Result(await doctor.Addendum(appointmentId,
                new ClinicalNoteAddendumRequest(AddendumMarker + " 2")));
            Assert.Equal(200, secondAddendum.Status);
            Assert.True(secondAddendum.Body!.Value.GetProperty("createdAtUtc").GetDateTimeOffset() >
                        firstAddendum.Body!.Value.GetProperty("createdAtUtc").GetDateTimeOffset());

            var timeline = await Result(await doctor.Timeline(PatientSelfId));
            Assert.Equal(200, timeline.Status);
            var noteJson = timeline.Body!.Value.GetProperty("notes")[0];
            Assert.Equal("Finalized", noteJson.GetProperty("status").GetString());
            Assert.Equal("v3", noteJson.GetProperty("body").GetString()!.Split(' ').Last());
            var addenda = noteJson.GetProperty("addenda").EnumerateArray().ToList();
            Assert.Equal(2, addenda.Count);
            Assert.Equal(AddendumMarker + " 1", addenda[0].GetProperty("body").GetString());
            Assert.Equal(AddendumMarker + " 2", addenda[1].GetProperty("body").GetString());
            Assert.Equal(DoctorUserId, addenda[0].GetProperty("authorUserId").GetInt32());
            Assert.Equal(DoctorUserId, noteJson.GetProperty("authorUserId").GetInt32());
            Assert.NotEqual(JsonValueKind.Null, noteJson.GetProperty("finalizedAtUtc").ValueKind);

            // SQLite triggers preserve the finalized record independently of HTTP code.
            await Assert.ThrowsAsync<SqliteException>(() => c2.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE ClinicalNotes SET Body = {"tampered"} WHERE AppointmentId = {appointmentId}"));
            await Assert.ThrowsAsync<SqliteException>(() => c2.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM ClinicalNotes WHERE AppointmentId = {appointmentId}"));
            var addendumId = addenda[0].GetProperty("addendumId").GetInt32();
            await Assert.ThrowsAsync<SqliteException>(() => c2.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM ClinicalNoteAddenda WHERE Id = {addendumId}"));
        }

        // Audit rows exist for each lifecycle step and contain no note/addendum text.
        await using (var auditDb = file.NewContext())
        {
            var rows = await auditDb.AuditLogs.Where(a => a.ActorUserId == DoctorUserId).ToListAsync();
            var actions = rows.Select(r => r.Action).ToHashSet();
            Assert.Contains(AuditActions.ClinicalNoteCreated, actions);
            Assert.Contains(AuditActions.ClinicalNoteUpdated, actions);
            Assert.Contains(AuditActions.ClinicalNoteFinalized, actions);
            Assert.Contains(AuditActions.ClinicalNoteAddendumAdded, actions);
            Assert.Contains(AuditActions.ClinicalChartViewed, actions);
            var noteRows = rows.Where(r => r.Action.StartsWith("clinical_note.", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(noteRows);
            Assert.All(noteRows, row =>
            {
                Assert.Equal("Doctor", row.ActorRole);
                Assert.NotNull(row.DetailsJson);
                Assert.Contains("clinicalNoteId", row.DetailsJson!);
                Assert.Contains("clinicId", row.DetailsJson!);
                var serialized = string.Join("|", row.Action, row.EntityType, row.EntityId, row.Outcome,
                    row.CorrelationId, row.DetailsJson);
                AssertMarkersAbsent(serialized);
                Assert.DoesNotContain("first concurrent edit", serialized);
            });
        }
    }

    [Fact]
    public async Task FollowUp_Validation_Timezone_RecommendedState_Cases_Statuses_And_Overdue()
    {
        using var test = new TestDb();
        var db = test.Db;
        var appointmentId = await BookAsync(db, CairoTime.Today.AddDays(1), 9 * 60);
        var clock = new TestUtcClock(DateTimeOffset.UtcNow);
        var doctor = Doctor(db, clock);
        var futureDate = CairoTime.Today.AddDays(3);

        // Validation: past instant, non-UTC offset, blank/oversized plan, invalid status.
        Assert.Equal(400, (await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            appointmentId, null, clock.GetUtcNow().AddHours(-1), PlanMarker)))).Status);
        Assert.Equal(400, (await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            appointmentId, null, new DateTimeOffset(2027, 1, 10, 10, 0, 0, TimeSpan.FromHours(2)), PlanMarker)))).Status);
        Assert.Equal(400, (await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            appointmentId, null, CairoDue(futureDate, 10, 0), "   ")))).Status);
        Assert.Equal(400, (await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            appointmentId, null, CairoDue(futureDate, 10, 0), new string('x', 1001))))).Status);
        Assert.Equal(404, (await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            999_999, null, CairoDue(futureDate, 10, 0), PlanMarker)))).Status);

        var caseResult = await Result(await doctor.CreateCase(new CareCaseCreateRequest(appointmentId, CaseMarker)));
        Assert.Equal(200, caseResult.Status);
        var caseId = caseResult.Body!.Value.GetProperty("caseId").GetInt32();
        Assert.Equal(404, (await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            appointmentId, 999_999, CairoDue(futureDate, 10, 0), PlanMarker)))).Status);

        var appointmentsBefore = await db.Appointments.CountAsync();
        var created = await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            appointmentId, caseId, CairoDue(futureDate, 10, 0), "  " + PlanMarker + "  ")));
        Assert.Equal(200, created.Status);
        var followUpId = created.Body!.Value.GetProperty("id").GetInt32();
        Assert.Equal(FollowUpStates.NeedsScheduling, created.Body.Value.GetProperty("status").GetString());
        Assert.Equal(caseId, created.Body.Value.GetProperty("caseId").GetInt32());
        Assert.Equal(Doctor1, created.Body.Value.GetProperty("doctorId").GetInt32());
        Assert.Equal(appointmentId, created.Body.Value.GetProperty("sourceAppointmentId").GetInt32());
        Assert.Equal(JsonValueKind.Null, created.Body.Value.GetProperty("bookedAppointmentId").ValueKind);
        Assert.False(created.Body.Value.GetProperty("isOverdue").GetBoolean());
        Assert.Equal(appointmentsBefore, await db.Appointments.CountAsync()); // no fake reservation

        // Stored instant is UTC and round-trips to the Cairo wall-clock time.
        var stored = await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId);
        var expectedDueUtc = CairoTime.ToUtc(futureDate, new TimeOnly(10, 0));
        Assert.Equal(expectedDueUtc, stored.DueAtUtc);
        var local = CairoTime.FromUtc(stored.DueAtUtc);
        Assert.Equal(futureDate, DateOnly.FromDateTime(local));
        Assert.Equal(new TimeOnly(10, 0), TimeOnly.FromDateTime(local));
        Assert.Equal(PlanMarker, stored.Plan);

        // Explicit timezone example: Cairo winter is UTC+2.
        var winterPlan = await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            appointmentId, null, new DateTimeOffset(2027, 1, 10, 10, 0, 0, TimeSpan.Zero), "winter plan")));
        Assert.Equal(200, winterPlan.Status);
        var winterStored = await db.CareFollowUps.AsNoTracking()
            .SingleAsync(f => f.Id == winterPlan.Body!.Value.GetProperty("id").GetInt32());
        Assert.Equal(new DateTime(2027, 1, 10, 10, 0, 0, DateTimeKind.Utc), winterStored.DueAtUtc);

        // A recommendation cannot be marked Scheduled without a real appointment.
        var fake = await Result(await doctor.ChangeFollowUp(followUpId,
            new FollowUpStatusRequest(FollowUpStates.Scheduled)));
        Assert.Equal(409, fake.Status);
        Assert.Equal("book_through_available_session", fake.Body!.Value.GetProperty("error").GetString());
        Assert.Equal(FollowUpStates.NeedsScheduling,
            (await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId)).Status);
        Assert.Equal(appointmentsBefore, await db.Appointments.CountAsync());
        Assert.Equal(400, (await Result(await doctor.ChangeFollowUp(followUpId,
            new FollowUpStatusRequest("MadeUp")))).Status);
        Assert.Equal(409, (await Result(await doctor.ChangeFollowUp(followUpId,
            new FollowUpStatusRequest(FollowUpStates.Completed)))).Status);

        // Overdue is derived from the UTC instant + current status, not a stored flag.
        var beforeTimeline = await Result(await doctor.Timeline(PatientSelfId));
        var beforeItem = beforeTimeline.Body!.Value.GetProperty("followUps").EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == followUpId);
        Assert.False(beforeItem.GetProperty("isOverdue").GetBoolean());
        clock.Advance(TimeSpan.FromDays(4)); // futureDate (10:00 Cairo) is now in the past relative to the clock
        var afterTimeline = await Result(await doctor.Timeline(PatientSelfId));
        var afterItem = afterTimeline.Body!.Value.GetProperty("followUps").EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == followUpId);
        Assert.True(afterItem.GetProperty("isOverdue").GetBoolean());
        Assert.Equal(caseId, afterItem.GetProperty("caseId").GetInt32());
        var overview = await Result(await doctor.Overview());
        var overdueInOverview = overview.Body!.Value.GetProperty("followUps").EnumerateArray()
            .Single(x => x.GetProperty("item").GetProperty("id").GetInt32() == followUpId);
        Assert.True(overdueInOverview.GetProperty("item").GetProperty("isOverdue").GetBoolean());

        // Cancel an unbooked recommendation; terminal and overdue calculations follow.
        var cancelled = await Result(await doctor.ChangeFollowUp(followUpId,
            new FollowUpStatusRequest(FollowUpStates.Cancelled)));
        Assert.Equal(200, cancelled.Status);
        Assert.Equal(FollowUpStates.Cancelled, cancelled.Body!.Value.GetProperty("status").GetString());
        Assert.False(cancelled.Body.Value.GetProperty("isOverdue").GetBoolean());
        Assert.Equal(409, (await Result(await doctor.ChangeFollowUp(followUpId,
            new FollowUpStatusRequest(FollowUpStates.Cancelled)))).Status);
        var cancelledTimeline = await Result(await doctor.Timeline(PatientSelfId));
        Assert.False(cancelledTimeline.Body!.Value.GetProperty("followUps").EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == followUpId)
            .GetProperty("isOverdue").GetBoolean());

        // Close the case (Version mandatory since Round 8); closed cases reject new
        // links, and closing twice is a conflict.
        var caseVersion = (await db.CareCases.AsNoTracking().SingleAsync(c => c.Id == caseId)).Version;
        var closed = await Result(await doctor.CloseCase(caseId,
            new CareCaseCloseRequest(caseVersion, "Recovered")));
        Assert.Equal(200, closed.Status);
        Assert.Equal(CareCaseStates.Closed, closed.Body!.Value.GetProperty("status").GetString());
        Assert.Equal(409, (await Result(await doctor.CloseCase(caseId))).Status);
        Assert.Equal(404, (await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            appointmentId, caseId, CairoDue(futureDate.AddDays(5), 10, 0), PlanMarker)))).Status);

        var auditRows = await db.AuditLogs.AsNoTracking().Where(a => a.ActorUserId == DoctorUserId).ToListAsync();
        Assert.Contains(auditRows, a => a.Action == AuditActions.FollowUpCreated && a.DetailsJson!.Contains("NeedsScheduling"));
        Assert.Contains(auditRows, a => a.Action == AuditActions.FollowUpChanged && a.DetailsJson!.Contains("Cancelled"));
        Assert.Contains(auditRows, a => a.Action == AuditActions.CareCaseCreated);
        Assert.Contains(auditRows, a => a.Action == AuditActions.CareCaseClosed);
        Assert.All(auditRows, a => AssertMarkersAbsent(string.Join("|", a.Action, a.DetailsJson)));
        Assert.All(auditRows, a => Assert.DoesNotContain("first concurrent edit", string.Join("|", a.Action, a.DetailsJson)));
    }

    [Fact]
    public async Task FollowUpBooking_OnlyRealAvailableSlots_ConflictRejected_CompletionRequiresEncounter()
    {
        using var test = new TestDb();
        var db = test.Db;
        var sourceAppointment = await BookAsync(db, CairoTime.Today.AddDays(1), 9 * 60);
        var clock = new TestUtcClock(DateTimeOffset.UtcNow);
        var doctor = Doctor(db, clock);
        var booking = DoctorAppointments(db, clock);
        var dueDate = CairoTime.Today.AddDays(3);
        const int dueMinutes = 10 * 60;

        var created = await Result(await doctor.CreateFollowUp(new CareFollowUpCreateRequest(
            sourceAppointment, null, CairoDue(dueDate, 10, 0), PlanMarker)));
        Assert.Equal(200, created.Status);
        var followUpId = created.Body!.Value.GetProperty("id").GetInt32();
        var dueSession = await SessionId(db, dueDate);
        var wrongDoctorSession = await SessionId(db, dueDate, Doctor3, Clinic1);
        var wrongClinicSession = await SessionId(db, dueDate, Doctor2Id, Clinic2);
        var earlierSession = await SessionId(db, CairoTime.Today.AddDays(2));

        // Wrong session, before-due session/time, non-aligned slot and past date are rejected.
        Assert.Equal(404, (await Result(await booking.BookFollowUp(followUpId,
            new DoctorFollowUpBookingDto(wrongDoctorSession, dueMinutes)))).Status);
        Assert.Equal(404, (await Result(await booking.BookFollowUp(followUpId,
            new DoctorFollowUpBookingDto(wrongClinicSession, dueMinutes)))).Status);
        Assert.Equal(404, (await Result(await booking.BookFollowUp(followUpId,
            new DoctorFollowUpBookingDto(earlierSession, dueMinutes)))).Status);
        Assert.Equal(404, (await Result(await booking.BookFollowUp(followUpId,
            new DoctorFollowUpBookingDto(dueSession, dueMinutes - 30)))).Status);
        Assert.Equal(400, (await Result(await booking.BookFollowUp(followUpId,
            new DoctorFollowUpBookingDto(dueSession, dueMinutes + 10)))).Status);
        Assert.Equal(FollowUpStates.NeedsScheduling,
            (await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId)).Status);

        // A real conflicting appointment makes the slot unavailable: no false booked state.
        var conflicting = await BookAsync(db, dueDate, dueMinutes);
        var appointmentsBefore = await db.Appointments.CountAsync();
        var conflict = await Result(await booking.BookFollowUp(followUpId,
            new DoctorFollowUpBookingDto(dueSession, dueMinutes)));
        Assert.Equal(409, conflict.Status);
        var afterConflict = await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId);
        Assert.Equal(FollowUpStates.NeedsScheduling, afterConflict.Status);
        Assert.Null(afterConflict.BookedAppointmentId);
        Assert.Equal(appointmentsBefore, await db.Appointments.CountAsync());
        Assert.False(await db.AuditLogs.AnyAsync(a => a.Action == AuditActions.FollowUpBooked));

        // A genuinely available later slot books through the normal appointment core.
        const int availableMinutes = 11 * 60;
        Clear(db);
        var booked = await Result(await DoctorAppointments(db, clock).BookFollowUp(followUpId,
            new DoctorFollowUpBookingDto(dueSession, availableMinutes)));
        Assert.Equal(200, booked.Status);
        Assert.Equal(FollowUpStates.Scheduled, booked.Body!.Value.GetProperty("status").GetString());
        var bookedAppointmentId = booked.Body.Value.GetProperty("bookedAppointmentId").GetInt32();
        Assert.NotEqual(0, bookedAppointmentId);
        var bookedRow = await db.CareFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUpId);
        Assert.Equal(FollowUpStates.Scheduled, bookedRow.Status);
        Assert.Equal(bookedAppointmentId, bookedRow.BookedAppointmentId);
        var appointment = await db.Appointments.AsNoTracking().SingleAsync(a => a.AppointmentID == bookedAppointmentId);
        Assert.Equal(PatientSelfId, appointment.PatientID);
        Assert.Equal(Doctor1, appointment.DoctorID);
        Assert.Equal(Clinic1, appointment.ClinicID);
        Assert.Equal(dueDate, appointment.AppointmentDate);
        Assert.Equal(new TimeOnly(11, 0), appointment.AppointmentTime);
        Assert.Equal(Lookup.Confirmed, appointment.BookingStatusID);
        Assert.Equal(CairoTime.ToUtc(dueDate, new TimeOnly(11, 0)), bookedRow.DueAtUtc);
        Assert.Equal(conflicting, await db.Appointments.Where(a => a.AppointmentDate == dueDate &&
            a.AppointmentTime == new TimeOnly(10, 0)).Select(a => a.AppointmentID).SingleAsync());
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == AuditActions.FollowUpBooked &&
            a.EntityId == followUpId.ToString() && a.DetailsJson!.Contains("Scheduled")));

        // Booking the same follow-up again is refused.
        Assert.Equal(409, (await Result(await booking.BookFollowUp(followUpId,
            new DoctorFollowUpBookingDto(dueSession, 12 * 60)))).Status);

        // Completion waits for the booked appointment; cancellation of a booked follow-up is blocked.
        Clear(db);
        Assert.Equal(409, (await Result(await Doctor(db, clock).ChangeFollowUp(followUpId,
            new FollowUpStatusRequest(FollowUpStates.Completed)))).Status);
        Assert.Equal(409, (await Result(await Doctor(db, clock).ChangeFollowUp(followUpId,
            new FollowUpStatusRequest(FollowUpStates.Cancelled)))).Status);
        var appt = await db.Appointments.SingleAsync(a => a.AppointmentID == bookedAppointmentId);
        appt.BookingStatusID = Lookup.Completed;
        await db.SaveChangesAsync();
        Clear(db);
        var completed = await Result(await Doctor(db, clock).ChangeFollowUp(followUpId,
            new FollowUpStatusRequest(FollowUpStates.Completed)));
        Assert.Equal(200, completed.Status);
        Assert.Equal(FollowUpStates.Completed, completed.Body!.Value.GetProperty("status").GetString());
        Assert.False(completed.Body.Value.GetProperty("isOverdue").GetBoolean());
        Assert.Equal(409, (await Result(await Doctor(db, clock).ChangeFollowUp(followUpId,
            new FollowUpStatusRequest(FollowUpStates.Cancelled)))).Status);

        // Scheduled-but-overdue becomes true once the clock passes the booked instant.
        var second = await Result(await Doctor(db, clock).CreateFollowUp(new CareFollowUpCreateRequest(
            sourceAppointment, null, CairoDue(dueDate, 12, 0), "second plan")));
        var secondId = second.Body!.Value.GetProperty("id").GetInt32();
        Clear(db);
        Assert.Equal(200, (await Result(await DoctorAppointments(db, clock).BookFollowUp(secondId,
            new DoctorFollowUpBookingDto(dueSession, 12 * 60)))).Status);
        clock.Advance(TimeSpan.FromDays(5));
        Clear(db);
        var overdueTimeline = await Result(await Doctor(db, clock).Timeline(PatientSelfId));
        var overdueItem = overdueTimeline.Body!.Value.GetProperty("followUps").EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == secondId);
        Assert.Equal(FollowUpStates.Scheduled, overdueItem.GetProperty("status").GetString());
        Assert.True(overdueItem.GetProperty("isOverdue").GetBoolean());
    }

    [Fact]
    public async Task Round7AMigration_UpgradesDisposableRound6EDatabase_AndRerunIsIdempotent()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var db = new AppDbContext(options))
        {
            const string round6E = "20261222111050_Round6EDisplayAuth";
            await db.GetService<IMigrator>().MigrateAsync(round6E);
            var pending = await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true);
            Assert.Equal(new[] { "20261222155125_Round7ADoctorWorkspace", "20261223035544_Round7BCaseManagement", "20261223092546_Round8FixAllHardening", "20261223194822_NoShowProtectionAndFlowCompletion", "20261223201321_DoctorSelfSignupApproval", "20261224050649_DoctorOwnClinic", "20261224053140_DoctorInvitesAndSessionSource", "20261224070000_SecurityReviewSessionClose", "20261224080000_RemoveEmailManualPasswordReset", "20261224090000_MergeFkOwnershipEventKey", "20261224175108_ClinicMapCoordinates", "20261224175832_ClinicPhotos" }, pending);
            Assert.Empty(await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true));
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.Contains("20261222155125_Round7ADoctorWorkspace", applied);
            Assert.Contains("20261223035544_Round7BCaseManagement", applied);
        }
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN " +
            "('CareCases','ClinicalNotes','ClinicalNoteAddenda','CareFollowUps')";
        Assert.Equal(4L, await cmd.ExecuteScalarAsync());
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name IN " +
            "('trg_ClinicalNotes_Finalized_NoUpdate','trg_ClinicalNotes_Finalized_NoDelete'," +
            "'trg_ClinicalNoteAddenda_NoUpdate','trg_ClinicalNoteAddenda_NoDelete')";
        Assert.Equal(4L, await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task HttpHost_RoleBoundaries_Privacy_AndBookingRoute_OnDisposableDatabase()
    {
        using var file = new FileTestDb();
        var capture = new LogCapture();
        int appointmentId;
        int sessionId;
        var today = CairoTime.Today;
        await using (var db = file.NewContext())
        {
            var session = await db.DoctorSessions
                .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == today && s.IsActive)
                .OrderBy(s => s.StartTime).FirstAsync();
            sessionId = session.SessionID;
            var appointment = new Appointment
            {
                DoctorID = session.DoctorID, ClinicID = session.ClinicID, PatientID = PatientSelfId,
                BookedByUserID = PatientUserId, BookingStatusID = Lookup.Confirmed,
                AppointmentDate = session.SessionDate, AppointmentTime = new TimeOnly(9, 0),
                DurationMinutes = 30, ConsultationPrice = 450m, QueueNumber = 901, SessionID = sessionId
            };
            db.Appointments.Add(appointment);
            await db.SaveChangesAsync();
            appointmentId = appointment.AppointmentID;
        }

        await using var host = await NotificationTestHost.StartAsync(file, jobs: false,
            configureServices: services => services.AddLogging(b => b.AddProvider(capture)));
        var patientToken = await host.LoginAsync("patient@ehgezly.local");
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var adminToken = await host.LoginAsync("admin@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");
        var doctor2Token = await host.LoginAsync("ahmed.khaled@ehgezly.local");

        // Unauthenticated and unauthorized roles are rejected across the whole workspace API.
        var (anonStatus, _) = await SendAsync(host, HttpMethod.Get, "/api/doctor-workspace/overview");
        Assert.Equal(HttpStatusCode.Unauthorized, anonStatus);
        string[] guardedCalls =
        {
            "GET /api/doctor-workspace/overview",
            "GET /api/doctor-workspace/patients/1/timeline",
            $"PUT /api/doctor-workspace/appointments/{appointmentId}/note",
            $"POST /api/doctor-workspace/appointments/{appointmentId}/note/finalize",
            $"POST /api/doctor-workspace/appointments/{appointmentId}/note/addenda",
            "POST /api/doctor-workspace/cases",
            "POST /api/doctor-workspace/follow-ups",
            "PUT /api/doctor-workspace/follow-ups/1/status",
            "POST /api/doctor-workspace/follow-ups/1/book"
        };
        foreach (var token in new[] { patientToken, receptionToken, adminToken })
        {
            foreach (var spec in guardedCalls)
            {
                var parts = spec.Split(' ', 2);
                var (status, _) = await SendAsync(host, new HttpMethod(parts[0]), parts[1], token,
                    parts[0] is "PUT" or "POST" ? new { body = "x", version = 0 } : null);
                Assert.Equal(HttpStatusCode.Forbidden, status);
            }
        }

        // Doctor 2 has no encounter with this patient: safe not-found, no existence leak.
        var (d2Timeline, d2Body) = await SendAsync(host, HttpMethod.Get,
            "/api/doctor-workspace/patients/1/timeline", doctor2Token);
        Assert.Equal(HttpStatusCode.NotFound, d2Timeline);
        Assert.Equal("patient_not_found", d2Body.GetProperty("error").GetString());

        // Authorized doctor writes draft -> finalizes -> addendum -> case -> follow-up.
        var draft = await OkAsync(host, HttpMethod.Put,
            $"/api/doctor-workspace/appointments/{appointmentId}/note", doctorToken,
            new { body = NoteMarker, version = 0 });
        var version = draft.GetProperty("version").GetInt64();
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(host, HttpMethod.Post,
            $"/api/doctor-workspace/appointments/{appointmentId}/note/addenda", doctorToken,
            new { body = AddendumMarker })).Item1);
        var finalized = await OkAsync(host, HttpMethod.Post,
            $"/api/doctor-workspace/appointments/{appointmentId}/note/finalize", doctorToken,
            new { version });
        version = finalized.GetProperty("version").GetInt64();
        await OkAsync(host, HttpMethod.Post,
            $"/api/doctor-workspace/appointments/{appointmentId}/note/addenda", doctorToken,
            new { body = AddendumMarker });
        var stale = await SendAsync(host, HttpMethod.Put,
            $"/api/doctor-workspace/appointments/{appointmentId}/note", doctorToken,
            new { body = "overwrite " + NoteMarker, version });
        Assert.Equal(HttpStatusCode.Conflict, stale.Item1);
        AssertMarkersAbsent(stale.Item2.GetRawText());

        var caseJson = await OkAsync(host, HttpMethod.Post, "/api/doctor-workspace/cases", doctorToken,
            new { appointmentId, label = CaseMarker });
        var caseId = caseJson.GetProperty("caseId").GetInt32();
        var dueDate = today.AddDays(3);
        var followUp = await OkAsync(host, HttpMethod.Post, "/api/doctor-workspace/follow-ups", doctorToken,
            new { appointmentId, caseId, dueAtUtc = CairoDue(dueDate, 10, 0), plan = PlanMarker });
        var followUpId = followUp.GetProperty("id").GetInt32();
        Assert.Equal("NeedsScheduling", followUp.GetProperty("status").GetString());

        // Book through the real route with a genuinely available slot.
        var dueSessionId = 0;
        await host.DbAsync(async db => { dueSessionId = await SessionId(db, dueDate); });
        var bookedFollowUp = await OkAsync(host, HttpMethod.Post,
            $"/api/doctor-workspace/follow-ups/{followUpId}/book", doctorToken,
            new { sessionId = dueSessionId, startMinutes = 10 * 60 });
        Assert.Equal("Scheduled", bookedFollowUp.GetProperty("status").GetString());
        var bookedAppointmentId = bookedFollowUp.GetProperty("bookedAppointmentId").GetInt32();
        Assert.True(bookedAppointmentId > 0);

        // Timeline is visible only to the authorizing doctor and includes own notes/addenda.
        var (timelineStatus, timeline) = await SendAsync(host, HttpMethod.Get,
            "/api/doctor-workspace/patients/1/timeline", doctorToken);
        Assert.Equal(HttpStatusCode.OK, timelineStatus);
        var timelineNotes = timeline.GetProperty("notes");
        Assert.Equal(NoteMarker, timelineNotes[0].GetProperty("body").GetString());
        Assert.Equal(AddendumMarker, timelineNotes[0].GetProperty("addenda")[0].GetProperty("body").GetString());
        Assert.Equal(PlanMarker, timeline.GetProperty("followUps")[0].GetProperty("plan").GetString());
        Assert.Equal(CaseMarker, timeline.GetProperty("cases")[0].GetProperty("label").GetString());
        var timelineRaw = timeline.GetRawText();
        Assert.Contains("NOTE-MARKER-7A", timelineRaw);
        Assert.Contains("ADDENDUM-MARKER-7A", timelineRaw);

        // Overview is doctor-only and never contains clinical note/addendum bodies.
        var (overviewStatus, overview) = await SendAsync(host, HttpMethod.Get,
            "/api/doctor-workspace/overview", doctorToken);
        Assert.Equal(HttpStatusCode.OK, overviewStatus);
        var overviewRaw = overview.GetRawText();
        Assert.DoesNotContain("NOTE-MARKER-7A", overviewRaw);
        Assert.DoesNotContain("ADDENDUM-MARKER-7A", overviewRaw);
        Assert.True(overview.TryGetProperty("queue", out _));

        // Appointment DTOs for staff and patient, notifications, queue snapshots and display
        // snapshots never contain note bodies, addenda, case labels, or follow-up plans.
        foreach (var token in new[] { doctorToken, patientToken, receptionToken })
        {
            var (apptStatus, apptBody) = await SendAsync(host, HttpMethod.Get, "/api/appointments", token);
            Assert.Equal(HttpStatusCode.OK, apptStatus);
            AssertMarkersAbsent(apptBody.GetRawText());
        }
        foreach (var token in new[] { doctorToken, receptionToken })
        {
            var (queueStatus, queueBody) = await SendAsync(host, HttpMethod.Get,
                $"/api/queues/sessions/{sessionId}", token);
            Assert.Equal(HttpStatusCode.OK, queueStatus);
            AssertMarkersAbsent(queueBody.GetRawText());
        }
        var (notifStatus, notifications) = await SendAsync(host, HttpMethod.Get, "/api/notifications", patientToken);
        Assert.Equal(HttpStatusCode.OK, notifStatus);
        AssertMarkersAbsent(notifications.GetRawText());

        // Queue check-in + display pairing/snapshot with real tokens.
        await OkAsync(host, HttpMethod.Post, $"/api/appointments/{appointmentId}/status", receptionToken,
            new { status = "CheckedIn" });
        var queues = await OkAsync(host, HttpMethod.Get, $"/api/queues/sessions/{sessionId}", doctorToken);
        AssertMarkersAbsent(queues.GetRawText());
        var mine = await OkAsync(host, HttpMethod.Get, $"/api/queues/appointments/{appointmentId}", patientToken);
        AssertMarkersAbsent(mine.GetRawText());
        var pairing = await OkAsync(host, HttpMethod.Post,
            $"/api/queues/sessions/{sessionId}/display-pairing", receptionToken,
            new { label = "Synthetic display", roomLabel = "Room 1" });
        var paired = await OkAsync(host, HttpMethod.Post, "/api/display/pair",
            body: new { code = pairing.GetProperty("code").GetString() });
        var displayToken = paired.GetProperty("token").GetString()!;
        var (displayStatus, display) = await SendAsync(host, HttpMethod.Get, "/api/display/snapshot",
            displayToken);
        if (displayStatus == HttpStatusCode.OK)
            AssertMarkersAbsent(display.GetRawText());
        else
        {
            // The display snapshot auth may require the HttpOnly cookie; read it via /api/display/session.
            var pairing2 = await OkAsync(host, HttpMethod.Post,
                $"/api/queues/sessions/{sessionId}/display-pairing", receptionToken,
                new { label = "Synthetic display 2", roomLabel = "Room 1" });
            using var pairReq = new HttpRequestMessage(HttpMethod.Post, "/api/display/session")
            { Content = JsonContent.Create(new { code = pairing2.GetProperty("code").GetString() }) };
            using var pairResp = await host.Client.SendAsync(pairReq);
            Assert.Equal(HttpStatusCode.OK, pairResp.StatusCode);
            var cookie = pairResp.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];
            using var snapReq = new HttpRequestMessage(HttpMethod.Get, "/api/display/snapshot");
            snapReq.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var snapResp = await host.Client.SendAsync(snapReq);
            Assert.Equal(HttpStatusCode.OK, snapResp.StatusCode);
            AssertMarkersAbsent(await snapResp.Content.ReadAsStringAsync());
        }

        // SignalR staff/display/patient payloads stay marker-free and note-free.
        var staffEvents = Channel.CreateUnbounded<JsonElement>();
        var displayEvents = Channel.CreateUnbounded<JsonElement>();
        var staff = BuildHub(host, doctorToken);
        var displayHub = BuildHub(host, displayToken);
        var patientHub = BuildHub(host, patientToken);
        staff.On<JsonElement>(QueueRealtimeEvents.StaffUpdated, p => staffEvents.Writer.TryWrite(p.Clone()));
        displayHub.On<JsonElement>(QueueRealtimeEvents.DisplayUpdated, p => displayEvents.Writer.TryWrite(p.Clone()));
        try
        {
            await staff.StartAsync();
            await displayHub.StartAsync();
            await patientHub.StartAsync();
            var staffSnapshot = await staff.InvokeAsync<JsonElement>("SubscribeSession", sessionId);
            AssertMarkersAbsent(staffSnapshot.GetRawText());
            var displaySnapshot = await displayHub.InvokeAsync<JsonElement>("SubscribeDisplay", sessionId);
            AssertMarkersAbsent(displaySnapshot.GetRawText());
            var patientSnapshot = await patientHub.InvokeAsync<JsonElement>("SubscribeAppointment", appointmentId);
            AssertMarkersAbsent(patientSnapshot.GetRawText());
            await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/call-next", doctorToken);
            using var timeout = new CancellationTokenSource(10000);
            var staffUpdate = await staffEvents.Reader.ReadAsync(timeout.Token);
            AssertMarkersAbsent(staffUpdate.GetRawText());
            Assert.True(staffUpdate.TryGetProperty("waitingCount", out _));
            using var displayTimeout = new CancellationTokenSource(10000);
            var displayUpdate = await displayEvents.Reader.ReadAsync(displayTimeout.Token);
            AssertMarkersAbsent(displayUpdate.GetRawText());
        }
        finally
        {
            await StopSafeAsync(staff);
            await StopSafeAsync(displayHub);
            await StopSafeAsync(patientHub);
        }

        // Audit stays sanitized and logs never capture clinical content.
        await host.DbAsync(async db =>
        {
            var rows = await db.AuditLogs.ToListAsync();
            Assert.Contains(rows, r => r.Action == AuditActions.ClinicalNoteFinalized);
            Assert.Contains(rows, r => r.Action == AuditActions.ClinicalNoteAddendumAdded);
            Assert.Contains(rows, r => r.Action == AuditActions.FollowUpBooked);
            Assert.All(rows, row => AssertMarkersAbsent(
                string.Join("|", row.Action, row.EntityType, row.EntityId, row.Outcome, row.DetailsJson)));
        });
        Assert.All(capture.Lines, line => AssertMarkersAbsent(line));
    }

    private static void AssertMarkersAbsent(string raw)
    {
        foreach (var token in MarkerTokens) Assert.DoesNotContain(token, raw);
        Assert.DoesNotContain("synthetic consultation note", raw);
        Assert.DoesNotContain("rewrite finalized", raw);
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

    private sealed class LogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }
        private sealed class Logger(LogCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                owner.Lines.Enqueue(formatter(state, exception) + " " + exception);
        }
    }
}

