using System.Text.Json;
using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>
/// No-show protection + flow-completion contracts: attendance confirmation, strikes,
/// booking gate, background sweep, next-available, profile/family/admin updates,
/// queue staff patientName (display stays nameless).
/// </summary>
public class NoShowProtectionTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static FixedClock CairoClock(DateOnly date, int hour, int minute = 0) =>
        new(new DateTimeOffset(CairoTime.ToUtc(date, new TimeOnly(hour, minute))));

    private static AppointmentsController Appts(AppDbContext db, int userId, TimeProvider clock,
        params string[] roles) =>
        As(new AppointmentsController(db, null, new PaymentService(db, TestGateways(), clock), clock),
            userId, roles);

    private static async Task<int> SessionId(AppDbContext db, int doctorId, int clinicId, DateOnly date) =>
        await db.DoctorSessions.Where(s => s.DoctorID == doctorId && s.ClinicID == clinicId &&
                                           s.SessionDate == date && s.IsActive)
            .Select(s => s.SessionID).FirstAsync();

    private static async Task<Appointment> DirectAppointment(AppDbContext db, DateOnly date, TimeOnly time,
        int status = Lookup.Confirmed, int patientId = PatientSelfId, int bookedBy = PatientUserId,
        DateTime? deadline = null, DateTime? confirmedAt = null, bool paid = false)
    {
        var sid = await SessionId(db, Doctor1, Clinic1,
            date >= CairoTime.Today ? date : CairoTime.Today);
        var a = new Appointment
        {
            DoctorID = Doctor1, ClinicID = Clinic1, PatientID = patientId, BookedByUserID = bookedBy,
            BookingStatusID = status, AppointmentDate = date, AppointmentTime = time,
            DurationMinutes = 30, ConsultationPrice = 450, SessionID = sid,
            AttendanceConfirmationDeadlineUtc = deadline,
            AttendanceConfirmedAtUtc = confirmedAt,
            AttendanceConfirmedByUserID = confirmedAt is null ? null : PatientUserId
        };
        db.Appointments.Add(a);
        await db.SaveChangesAsync();
        if (paid)
        {
            db.Payments.Add(new Payment
            {
                AppointmentID = a.AppointmentID, PaymentMethodID = Lookup.MethodCash,
                PaymentStatusID = Lookup.PayPaid, Amount = 450, PaidAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        db.ChangeTracker.Clear();
        return a;
    }

    private static async Task AddStrike(AppDbContext db, int points, DateTime createdUtc,
        int userId = PatientUserId, DateTime? expiresUtc = null)
    {
        var dummy = await DirectAppointment(db, CairoTime.Today.AddDays(-2), new TimeOnly(9, 0),
            status: Lookup.Cancelled);
        db.NoShowStrikes.Add(new NoShowStrike
        {
            UserID = userId, PatientID = PatientSelfId, AppointmentID = dummy.AppointmentID,
            Kind = NoShowStrikeKinds.NoShow, Points = points,
            CreatedAtUtc = createdUtc, ExpiresAtUtc = expiresUtc ?? createdUtc.AddDays(90)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    // ------------------------------------------------------------ deadline + confirm

    [Fact]
    public async Task Booking_SetsDeadlineSnapshot_AndDtoContract()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(2);
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        var clock = CairoClock(CairoTime.Today, 8);
        var (st, body) = await Result(await Appts(db, PatientUserId, clock, "Patient")
            .Book(new BookDto { SessionID = sid, StartMinutes = 9 * 60, PatientID = PatientSelfId }));
        Assert.Equal(200, st);
        var expectedDeadline = CairoTime.ToUtc(date, new TimeOnly(9, 0)).AddHours(-3);
        Assert.Equal(expectedDeadline,
            DateTime.Parse(body!.Value.GetProperty("attendanceConfirmationDeadlineUtc").GetString()!).ToUniversalTime());
        Assert.Equal(JsonValueKind.Null, body.Value.GetProperty("attendanceConfirmedAtUtc").ValueKind);
        Assert.True(body.Value.GetProperty("attendanceConfirmationRequired").GetBoolean());
    }

    [Fact]
    public async Task Booking_InsideDeadlineWindow_AndWalkIn_AreExempt()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(1);
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        // Two hours before the slot: inside the 3h deadline window.
        var inside = await BookingEngine.BookCoreAsync(db, CairoClock(date, 7),
            sid, 9 * 60, PatientSelfId, PatientUserId);
        Assert.Null(inside.AttendanceConfirmationDeadlineUtc);
        db.ChangeTracker.Clear();

        // Receptionist walk-in (no owner account) booked days ahead: still exempt.
        var date2 = CairoTime.Today.AddDays(3);
        var sid2 = await SessionId(db, Doctor1, Clinic1, date2);
        var (st, body) = await Result(await Appts(db, ReceptionUserId, CairoClock(CairoTime.Today, 8),
                "Receptionist")
            .Book(new BookDto
            {
                SessionID = sid2, StartMinutes = 9 * 60,
                WalkInName = "مريض مباشر", WalkInPhone = "01000009998"
            }));
        Assert.Equal(200, st);
        Assert.Equal(JsonValueKind.Null,
            body!.Value.GetProperty("attendanceConfirmationDeadlineUtc").ValueKind);
        Assert.False(body.Value.GetProperty("attendanceConfirmationRequired").GetBoolean());
    }

    [Fact]
    public async Task ConfirmAttendance_OwnerOnly_Idempotent_AfterDeadline409()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(2);
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        var clock = CairoClock(CairoTime.Today, 8);
        var ctrl = Appts(db, PatientUserId, clock, "Patient");
        var (_, body) = await Result(await ctrl.Book(
            new BookDto { SessionID = sid, StartMinutes = 9 * 60, PatientID = PatientSelfId }));
        var id = body!.Value.GetProperty("id").GetInt32();

        // Another account holding the Patient role cannot confirm someone else's booking.
        Assert.Equal(404, (await Result(await Appts(db, ReceptionUserId, clock, "Patient")
            .ConfirmAttendance(id))).Status);

        var (st, confirmed) = await Result(await ctrl.ConfirmAttendance(id));
        Assert.Equal(200, st);
        Assert.NotEqual(JsonValueKind.Null,
            confirmed!.Value.GetProperty("attendanceConfirmedAtUtc").ValueKind);
        Assert.False(confirmed.Value.GetProperty("attendanceConfirmationRequired").GetBoolean());
        // Idempotent replay, even after the deadline has passed.
        var afterDeadline = CairoClock(date, 7, 30); // deadlines were 06:00 / 07:00 Cairo
        Assert.Equal(200, (await Result(await Appts(db, PatientUserId, afterDeadline, "Patient")
            .ConfirmAttendance(id))).Status);

        // A different, still-unconfirmed booking cannot be confirmed after its deadline.
        var (_, body2) = await Result(await ctrl.Book(
            new BookDto { SessionID = sid, StartMinutes = 10 * 60, PatientID = PatientSonId }));
        var id2 = body2!.Value.GetProperty("id").GetInt32();
        var (late, lateBody) = await Result(await Appts(db, PatientUserId, afterDeadline, "Patient")
            .ConfirmAttendance(id2));
        Assert.Equal(409, late);
        Assert.Equal("attendance_confirmation_closed", lateBody!.Value.GetProperty("code").GetString());

        // Cancelled bookings cannot be confirmed.
        var cancelled = await DirectAppointment(db, date, new TimeOnly(12, 0), status: Lookup.Cancelled);
        Assert.Equal(409, (await Result(await ctrl.ConfirmAttendance(cancelled.AppointmentID))).Status);
    }

    // ------------------------------------------------------------ gate + standing

    [Fact]
    public async Task Gate_LimitedPoints_OneActiveBooking_RestrictedPoints_Blocked_StaffExempt()
    {
        using var t = new TestDb();
        var db = t.Db;
        var now = DateTime.UtcNow;
        await AddStrike(db, 2, now.AddDays(-1));
        var date = CairoTime.Today.AddDays(2);
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        var clock = CairoClock(CairoTime.Today, 8);
        var ctrl = Appts(db, PatientUserId, clock, "Patient");

        var (standingSt, standing) = await Result(await ctrl.NoShowStanding());
        Assert.Equal(200, standingSt);
        Assert.Equal(2, standing!.Value.GetProperty("activePoints").GetInt32());
        Assert.Equal(1, standing.Value.GetProperty("maxActiveBookings").GetInt32());
        Assert.Equal(JsonValueKind.Null, standing.Value.GetProperty("restrictedUntilUtc").ValueKind);

        Assert.Equal(200, (await Result(await ctrl.Book(
            new BookDto { SessionID = sid, StartMinutes = 9 * 60, PatientID = PatientSelfId }))).Status);
        var (second, secondBody) = await Result(await ctrl.Book(
            new BookDto { SessionID = sid, StartMinutes = 10 * 60, PatientID = PatientSonId }));
        Assert.Equal(409, second);
        Assert.Equal("too_many_active_bookings", secondBody!.Value.GetProperty("code").GetString());

        // Reach the restriction threshold: self-booking is blocked entirely...
        await AddStrike(db, 2, now);
        var (_, standing2) = await Result(await ctrl.NoShowStanding());
        Assert.Equal(4, standing2!.Value.GetProperty("activePoints").GetInt32());
        Assert.Equal(0, standing2.Value.GetProperty("maxActiveBookings").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, standing2.Value.GetProperty("restrictedUntilUtc").ValueKind);
        var (blocked, blockedBody) = await Result(await ctrl.Book(
            new BookDto { SessionID = sid, StartMinutes = 11 * 60, PatientID = PatientSelfId }));
        Assert.Equal(403, blocked);
        Assert.Equal("no_show_booking_restricted", blockedBody!.Value.GetProperty("code").GetString());

        // ...but receptionist walk-in booking and rescheduling the existing booking stay exempt.
        Assert.Equal(200, (await Result(await Appts(db, ReceptionUserId, clock, "Receptionist")
            .Book(new BookDto
            {
                SessionID = sid, StartMinutes = 12 * 60,
                WalkInName = "مريض مباشر", WalkInPhone = "01000009997"
            }))).Status);
        var existingId = await db.Appointments.Where(a => a.PatientID == PatientSelfId &&
                a.BookingStatusID == Lookup.Confirmed)
            .Select(a => a.AppointmentID).FirstAsync();
        Assert.Equal(200, (await Result(await ctrl.Reschedule(existingId,
            new RescheduleDto { SessionID = sid, StartMinutes = 13 * 60 }))).Status);
    }

    [Fact]
    public async Task Standing_ExpiredAndRevokedStrikesDoNotCount()
    {
        using var t = new TestDb();
        var db = t.Db;
        var now = DateTime.UtcNow;
        await AddStrike(db, 2, now.AddDays(-100), expiresUtc: now.AddDays(-10));
        await AddStrike(db, 2, now.AddDays(-1));
        var ctrl = Appts(db, PatientUserId, TimeProvider.System, "Patient");
        var (_, standing) = await Result(await ctrl.NoShowStanding());
        Assert.Equal(2, standing!.Value.GetProperty("activePoints").GetInt32());

        // Admin revocation drops the points; replaying the revoke is idempotent.
        var strikeId = await db.NoShowStrikes
            .Where(s => s.RevokedAtUtc == null && s.ExpiresAtUtc > now)
            .Select(s => s.Id).FirstAsync();
        var admin = AdminExtras(db);
        var (st, revoked) = await Result(await admin.RevokeStrike(strikeId,
            new RevokeStrikeDto { Reason = "عذر طبي موثق" }));
        Assert.Equal(200, st);
        Assert.NotEqual(JsonValueKind.Null, revoked!.Value.GetProperty("revokedAtUtc").ValueKind);
        Assert.Equal(200, (await Result(await admin.RevokeStrike(strikeId,
            new RevokeStrikeDto { Reason = "تكرار" }))).Status);
        var (_, standing2) = await Result(await ctrl.NoShowStanding());
        Assert.Equal(0, standing2!.Value.GetProperty("activePoints").GetInt32());
        Assert.Equal(JsonValueKind.Null, standing2.Value.GetProperty("maxActiveBookings").ValueKind);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == AuditActions.NoShowStrikeRevoked));
    }

    // ------------------------------------------------------------ strike recording

    [Fact]
    public async Task Strikes_LateCancelOnePoint_EarlyAndStaffCancelNone_ManualNoShowTwo()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(1);
        // Booked by reception for the owned patient: points land on the owner, not BookedBy.
        var late = await DirectAppointment(db, date, new TimeOnly(9, 0), bookedBy: ReceptionUserId);
        var clock = CairoClock(date, 7, 30); // 90 minutes before start
        Assert.Equal(200, (await Result(await Appts(db, PatientUserId, clock, "Patient")
            .ChangeStatus(late.AppointmentID, new StatusDto { Status = "Cancelled" }))).Status);
        var strike = await db.NoShowStrikes.SingleAsync();
        Assert.Equal(PatientUserId, strike.UserID);
        Assert.Equal(1, strike.Points);
        Assert.Equal(NoShowStrikeKinds.LateCancel, strike.Kind);

        // Early patient cancel (>3h) and late receptionist cancel: no strike.
        var early = await DirectAppointment(db, date, new TimeOnly(12, 0));
        Assert.Equal(200, (await Result(await Appts(db, PatientUserId, CairoClock(date, 7, 30), "Patient")
            .ChangeStatus(early.AppointmentID, new StatusDto { Status = "Cancelled" }))).Status);
        var staffCancel = await DirectAppointment(db, date, new TimeOnly(10, 0));
        Assert.Equal(200, (await Result(await Appts(db, ReceptionUserId, CairoClock(date, 8, 30), "Receptionist")
            .ChangeStatus(staffCancel.AppointmentID, new StatusDto { Status = "Cancelled" }))).Status);
        Assert.Equal(1, await db.NoShowStrikes.CountAsync());

        // Manual NoShow by reception after the start: 2 points.
        var missed = await DirectAppointment(db, CairoTime.Today, new TimeOnly(9, 0));
        Assert.Equal(200, (await Result(await Appts(db, ReceptionUserId, CairoClock(CairoTime.Today, 10),
                "Receptionist")
            .ChangeStatus(missed.AppointmentID, new StatusDto { Status = "NoShow" }))).Status);
        var noShowStrike = await db.NoShowStrikes.SingleAsync(s => s.AppointmentID == missed.AppointmentID);
        Assert.Equal(2, noShowStrike.Points);
        Assert.Equal(NoShowStrikeKinds.NoShow, noShowStrike.Kind);
    }

    [Fact]
    public async Task Strike_RecordedOncePerAppointment()
    {
        using var t = new TestDb();
        var db = t.Db;
        var a = await DirectAppointment(db, CairoTime.Today.AddDays(1), new TimeOnly(9, 0));
        db.ChangeTracker.Clear();
        var tracked = await db.Appointments.Include(x => x.Patient)
            .SingleAsync(x => x.AppointmentID == a.AppointmentID);
        var options = NoShowProtectionOptions.Default;
        Assert.True(await NoShowProtection.RecordStrikeAsync(db, options, tracked,
            NoShowStrikeKinds.NoShow, 2, DateTime.UtcNow));
        Assert.False(await NoShowProtection.RecordStrikeAsync(db, options, tracked,
            NoShowStrikeKinds.NoShow, 2, DateTime.UtcNow));
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.NoShowStrikes.CountAsync());
        // Append-only: editing points through EF is rejected.
        var strike = await db.NoShowStrikes.SingleAsync();
        strike.Points = 99;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    // ------------------------------------------------------------ sweep

    [Fact]
    public async Task Sweep_PromptsOnceInsideConfirmWindow()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(1);
        var deadline = CairoTime.ToUtc(date, new TimeOnly(9, 0)).AddHours(-3);
        var a = await DirectAppointment(db, date, new TimeOnly(9, 0), deadline: deadline);
        // 20h before start: inside the 24h confirm window, before the deadline.
        var clock = new FixedClock(new DateTimeOffset(deadline.AddHours(-17)));
        var first = await NoShowProtection.RunSweepAsync(db, NoShowProtectionOptions.Default, clock);
        Assert.Equal(1, first.Prompted);
        db.ChangeTracker.Clear();
        Assert.NotNull((await db.Appointments.SingleAsync(x => x.AppointmentID == a.AppointmentID))
            .AttendanceConfirmationPromptedAtUtc);
        Assert.Equal(1, await db.Notifications.CountAsync(n =>
            n.UserID == PatientUserId && n.RelatedAppointmentID == a.AppointmentID));
        var second = await NoShowProtection.RunSweepAsync(db, NoShowProtectionOptions.Default, clock);
        Assert.Equal(0, second.Prompted);
        Assert.Equal(1, await db.Notifications.CountAsync(n =>
            n.UserID == PatientUserId && n.RelatedAppointmentID == a.AppointmentID));
    }

    [Fact]
    public async Task Sweep_AutoCancelsUnconfirmedUnpaid_PaidConfirmedAndExemptSurvive()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(1);
        var deadline = CairoTime.ToUtc(date, new TimeOnly(9, 0)).AddHours(-3);
        var victim = await DirectAppointment(db, date, new TimeOnly(9, 0), deadline: deadline);
        var paid = await DirectAppointment(db, date, new TimeOnly(10, 0),
            deadline: deadline.AddHours(1), paid: true);
        var confirmed = await DirectAppointment(db, date, new TimeOnly(11, 0),
            deadline: deadline.AddHours(2), confirmedAt: DateTime.UtcNow);
        var exempt = await DirectAppointment(db, date, new TimeOnly(12, 0), deadline: null);
        var clock = new FixedClock(new DateTimeOffset(deadline.AddMinutes(30)));

        var result = await NoShowProtection.RunSweepAsync(db, NoShowProtectionOptions.Default, clock);
        Assert.Equal(1, result.AutoCancelled);
        db.ChangeTracker.Clear();
        Assert.Equal(Lookup.Cancelled, (await db.Appointments
            .SingleAsync(x => x.AppointmentID == victim.AppointmentID)).BookingStatusID);
        foreach (var survivor in new[] { paid, confirmed, exempt })
            Assert.Equal(Lookup.Confirmed, (await db.Appointments
                .SingleAsync(x => x.AppointmentID == survivor.AppointmentID)).BookingStatusID);
        var strike = await db.NoShowStrikes.SingleAsync();
        Assert.Equal(1, strike.Points);
        Assert.Equal(NoShowStrikeKinds.AutoCancelUnconfirmed, strike.Kind);
        Assert.True(await db.AppointmentStatusHistory.AnyAsync(h =>
            h.AppointmentID == victim.AppointmentID && h.BookingStatusID == Lookup.Cancelled));
        Assert.True(await db.AuditLogs.AnyAsync(x => x.Action == AuditActions.AppointmentAutoCancelled));
        // Second sweep is a no-op for the cancelled row.
        Assert.Equal(0, (await NoShowProtection.RunSweepAsync(
            db, NoShowProtectionOptions.Default, clock)).AutoCancelled);
    }

    [Fact]
    public async Task Sweep_AutoNoShowAfterGrace_CheckedInExempt_UnconfirmedUnpaidStaysAutoCancel()
    {
        using var t = new TestDb();
        var db = t.Db;
        var today = CairoTime.Today;
        var missed = await DirectAppointment(db, today, new TimeOnly(9, 0));
        var checkedIn = await DirectAppointment(db, today, new TimeOnly(9, 30),
            status: Lookup.CheckedIn);
        // Unconfirmed + unpaid + deadline passed + start passed: 1-point auto-cancel, not no-show.
        var unconfirmed = await DirectAppointment(db, today, new TimeOnly(10, 0),
            deadline: CairoTime.ToUtc(today, new TimeOnly(7, 0)));
        var clock = CairoClock(today, 11); // >45min after every start above
        var result = await NoShowProtection.RunSweepAsync(db, NoShowProtectionOptions.Default, clock);
        Assert.Equal(1, result.AutoNoShows);
        Assert.Equal(1, result.AutoCancelled);
        db.ChangeTracker.Clear();
        Assert.Equal(Lookup.NoShow, (await db.Appointments
            .SingleAsync(x => x.AppointmentID == missed.AppointmentID)).BookingStatusID);
        Assert.Equal(Lookup.CheckedIn, (await db.Appointments
            .SingleAsync(x => x.AppointmentID == checkedIn.AppointmentID)).BookingStatusID);
        Assert.Equal(Lookup.Cancelled, (await db.Appointments
            .SingleAsync(x => x.AppointmentID == unconfirmed.AppointmentID)).BookingStatusID);
        Assert.Equal(2, (await db.NoShowStrikes
            .SingleAsync(s => s.AppointmentID == missed.AppointmentID)).Points);
        Assert.Equal(1, (await db.NoShowStrikes
            .SingleAsync(s => s.AppointmentID == unconfirmed.AppointmentID)).Points);
    }

    // ------------------------------------------------------------ next available

    [Fact]
    public async Task NextAvailable_SkipsBusyCapacityDailyCapAndExceptions()
    {
        using var t = new TestDb();
        var db = t.Db;
        var tomorrow = CairoTime.Today.AddDays(1);
        var clock = CairoClock(CairoTime.Today, 20, 45); // today's grid is exhausted
        var assignment = new[] { new NextAvailable.Assignment(Doctor1, Clinic1, 30, null) };

        var next = await NextAvailable.ComputeAsync(db, assignment, clock);
        Assert.Equal($"{tomorrow:yyyy-MM-dd}T09:00:00",
            NextAvailable.Iso(next[(Doctor1, Clinic1)])![..19]);

        // Occupy 09:00 tomorrow -> 09:30.
        await DirectAppointment(db, tomorrow, new TimeOnly(9, 0), patientId: PatientSonId);
        next = await NextAvailable.ComputeAsync(db, assignment, clock);
        Assert.Equal($"{tomorrow:yyyy-MM-dd}T09:30:00",
            NextAvailable.Iso(next[(Doctor1, Clinic1)])![..19]);

        // Daily cap of 1 already reached tomorrow -> day after.
        next = await NextAvailable.ComputeAsync(db,
            new[] { new NextAvailable.Assignment(Doctor1, Clinic1, 30, 1) }, clock);
        Assert.Equal($"{tomorrow.AddDays(1):yyyy-MM-dd}T09:00:00",
            NextAvailable.Iso(next[(Doctor1, Clinic1)])![..19]);

        // Full-day exception tomorrow -> day after, even though the session row still exists.
        db.DoctorScheduleExceptions.Add(new DoctorScheduleException
        {
            DoctorID = Doctor1, ClinicID = Clinic1, ExceptionDate = tomorrow, IsAvailable = false
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        next = await NextAvailable.ComputeAsync(db, assignment, clock);
        Assert.Equal($"{tomorrow.AddDays(1):yyyy-MM-dd}T09:00:00",
            NextAvailable.Iso(next[(Doctor1, Clinic1)])![..19]);

        // Public directory + profile carry the contract fields.
        var (st, doctors) = await Result(await Public(db).Doctors(null, null, null));
        Assert.Equal(200, st);
        var row = doctors!.Value.EnumerateArray().First(d => d.GetProperty("doctorId").GetInt32() == Doctor1);
        Assert.True(row.TryGetProperty("nextAvailableAt", out _));
        Assert.True(row.TryGetProperty("nextAvailableClinicId", out _));
        var (pst, profile) = await Result(await Public(db).DoctorProfile(Doctor1));
        Assert.Equal(200, pst);
        Assert.True(profile!.Value.TryGetProperty("nextAvailableAt", out _));
        Assert.True(profile.Value.GetProperty("clinics")[0].TryGetProperty("nextAvailableAt", out _));
    }

    // ------------------------------------------------------------ profile + family

    [Fact]
    public async Task UpdateMe_ChangesNamePhoneSyncsSelfPatient_UniquenessEnforced()
    {
        using var t = new TestDb();
        var db = t.Db;
        var ctrl = As(new AuthController(db, Config()), PatientUserId, "Patient");
        var (st, body) = await Result(await ctrl.UpdateMe(
            new UpdateMeDto { FullName = "عمر حسن الجديد", Phone = "01111111111" }));
        Assert.Equal(200, st);
        Assert.Equal("+201111111111", body!.Value.GetProperty("phone").GetString());
        Assert.Equal("patient@ehgezly.local", body.Value.GetProperty("email").GetString());
        var self = await db.Patients.AsNoTracking().SingleAsync(p => p.PatientID == PatientSelfId);
        Assert.Equal("عمر حسن الجديد", self.FullName);
        Assert.Equal("+201111111111", self.Phone);

        // Another account's phone and a malformed phone are rejected; identity stays put.
        Assert.Equal(409, (await Result(await ctrl.UpdateMe(
            new UpdateMeDto { FullName = "عمر", Phone = "01000000003" }))).Status);
        Assert.Equal(400, (await Result(await ctrl.UpdateMe(
            new UpdateMeDto { FullName = "عمر", Phone = "123" }))).Status);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == AuditActions.UserProfileUpdated));
    }

    [Fact]
    public async Task Family_ExpandedRelationships_UpdateDeleteRules()
    {
        using var t = new TestDb();
        var db = t.Db;
        var ctrl = As(new PortalController(db), PatientUserId, "Patient");
        foreach (var rel in new[] { "Father", "Mother", "Spouse", "Brother", "Sister" })
            Assert.Equal(200, (await Result(await ctrl.AddFamily(
                new FamilyMemberDto { FullName = $"قريب {rel}", RelationshipType = rel }))).Status);
        Assert.Equal(400, (await Result(await ctrl.AddFamily(
            new FamilyMemberDto { FullName = "نفسي", RelationshipType = "Self" }))).Status);

        // Update own member; another owner gets 404; Self is protected.
        var (st, updated) = await Result(await ctrl.UpdateFamily(PatientSonId,
            new FamilyMemberDto { FullName = "علي عمر المعدل", RelationshipType = "Brother" }));
        Assert.Equal(200, st);
        Assert.Equal("Brother", updated!.Value.GetProperty("relationshipType").GetString());
        var outsider = As(new PortalController(db), ReceptionUserId, "Patient");
        Assert.Equal(404, (await Result(await outsider.UpdateFamily(PatientSonId,
            new FamilyMemberDto { FullName = "x y", RelationshipType = "Son" }))).Status);
        Assert.Equal(400, (await Result(await ctrl.UpdateFamily(PatientSelfId,
            new FamilyMemberDto { FullName = "x y", RelationshipType = "Son" }))).Status);
        Assert.Equal(400, (await Result(await ctrl.DeleteFamily(PatientSelfId))).Status);

        // No-history member hard-deletes; member with history deactivates.
        var father = await db.Patients.SingleAsync(p => p.RelationshipType == "Father");
        var (dst, dbody) = await Result(await ctrl.DeleteFamily(father.PatientID));
        Assert.Equal(200, dst);
        Assert.True(dbody!.Value.GetProperty("deleted").GetBoolean());
        Assert.False(await db.Patients.AnyAsync(p => p.PatientID == father.PatientID));

        await DirectAppointment(db, CairoTime.Today.AddDays(-1), new TimeOnly(9, 0),
            status: Lookup.Completed, patientId: PatientSonId);
        var (hst, hbody) = await Result(await ctrl.DeleteFamily(PatientSonId));
        Assert.Equal(200, hst);
        Assert.False(hbody!.Value.GetProperty("deleted").GetBoolean());
        Assert.False((await db.Patients.AsNoTracking()
            .SingleAsync(p => p.PatientID == PatientSonId)).IsActive);

        // Future occupying booking blocks removal.
        var mother = await db.Patients.SingleAsync(p => p.RelationshipType == "Mother");
        await DirectAppointment(db, CairoTime.Today.AddDays(2), new TimeOnly(9, 0),
            patientId: mother.PatientID);
        Assert.Equal(409, (await Result(await ctrl.DeleteFamily(mother.PatientID))).Status);
    }

    // ------------------------------------------------------------ admin updates

    [Fact]
    public async Task Admin_ClinicDoctorReceptionistAssignmentUpdates_WithAudit()
    {
        using var t = new TestDb();
        var db = t.Db;
        var admin = AdminExtras(db);

        var (cst, clinic) = await Result(await admin.UpdateClinic(Clinic1, new ClinicDto
        {
            Name = "مركز كير الطبي الجديد", Address = "مدينة نصر، القاهرة",
            Phone = "0226700099", Email = "Care@Example.com"
        }));
        Assert.Equal(200, cst);
        Assert.Equal("care@example.com", clinic!.Value.GetProperty("email").GetString());
        Assert.Equal(404, (await Result(await admin.UpdateClinic(9999, new ClinicDto
        { Name = "عيادة", Address = "عنوان" }))).Status);
        Assert.Equal(200, (await Result(await admin.SetClinicActive(Clinic1,
            new ActiveDto { IsActive = false }))).Status);
        Assert.False((await db.Clinics.AsNoTracking().SingleAsync(c => c.ClinicID == Clinic1)).IsActive);
        Assert.Equal(200, (await Result(await admin.SetClinicActive(Clinic1,
            new ActiveDto { IsActive = true }))).Status);

        var specId = await db.Specializations.Where(s => s.Name == "Dermatology")
            .Select(s => s.SpecializationID).FirstAsync();
        var (dst, doctor) = await Result(await admin.UpdateDoctor(Doctor1, new UpdateDoctorDto
        {
            FullName = "د. سارة أحمد المعدلة", Phone = "01222222222",
            SpecializationID = specId, Subtitle = "استشاري"
        }));
        Assert.Equal(200, dst);
        Assert.Equal(specId, doctor!.Value.GetProperty("specializationId").GetInt32());
        Assert.Equal("+201222222222", doctor.Value.GetProperty("phone").GetString());
        // Duplicate phone across accounts conflicts.
        Assert.Equal(409, (await Result(await admin.UpdateDoctor(Doctor1,
            new UpdateDoctorDto { Phone = "01000000003" }))).Status);

        var receptionistId = await db.Receptionists.Select(r => r.ReceptionistID).FirstAsync();
        var (rst, receptionist) = await Result(await admin.UpdateReceptionist(receptionistId,
            new UpdateReceptionistDto { FullName = "نور علي المعدلة", ClinicID = 2 }));
        Assert.Equal(200, rst);
        var clinics = receptionist!.Value.GetProperty("clinics");
        Assert.Equal(1, clinics.GetArrayLength());
        Assert.Equal(2, clinics[0].GetProperty("clinicId").GetInt32());

        var (ast, assignment) = await Result(await admin.UpdateAssignment(Doctor1, Clinic1,
            new UpdateAssignmentDto { Price = 500, DurationMinutes = 20, MaxPatientsPerDay = 10 }));
        Assert.Equal(200, ast);
        Assert.Equal(500m, assignment!.Value.GetProperty("price").GetDecimal());
        Assert.Equal(10, assignment.Value.GetProperty("maxPatientsPerDay").GetInt32());
        var (_, cleared) = await Result(await admin.UpdateAssignment(Doctor1, Clinic1,
            new UpdateAssignmentDto { Price = 500, DurationMinutes = 20, MaxPatientsPerDay = null }));
        Assert.Equal(JsonValueKind.Null, cleared!.Value.GetProperty("maxPatientsPerDay").ValueKind);
        Assert.Equal(404, (await Result(await admin.UpdateAssignment(Doctor1, 9999,
            new UpdateAssignmentDto { Price = 1 }))).Status);

        foreach (var action in new[]
                 {
                     AuditActions.ClinicUpdated, AuditActions.ClinicDeactivated,
                     AuditActions.ClinicActivated, AuditActions.DoctorUpdated,
                     AuditActions.ReceptionistUpdated, AuditActions.AssignmentUpdated
                 })
            Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == action), action);
    }

    // ------------------------------------------------------------ queue names

    [Fact]
    public async Task Queue_StaffSnapshotHasPatientName_DisplaySnapshotDoesNot_QueueNoShowStrikes()
    {
        using var t = new TestDb();
        var db = t.Db;
        var today = CairoTime.Today;
        var a = await DirectAppointment(db, today, new TimeOnly(10, 0));
        var clock = CairoClock(today, 9);
        var audit = new AuditService(db, user: null);
        var queue = new QueueService(db, clock);
        var entry = await queue.CheckInAsync(a.AppointmentID, audit);

        var staff = await QueueRealtimePayloads.BuildStaffSnapshotAsync(db, a.SessionID);
        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var staffJson = JsonSerializer.Serialize(staff, jsonOptions);
        Assert.Contains("patientName", staffJson);
        Assert.Contains("عمر حسن", staffJson);

        var display = await QueueRealtimePayloads.BuildDisplaySnapshotAsync(db, a.SessionID);
        var displayJson = JsonSerializer.Serialize(display, jsonOptions);
        Assert.DoesNotContain("patientName", displayJson);
        Assert.DoesNotContain("عمر حسن", displayJson);

        var snapshot = await queue.SnapshotAsync(a.SessionID);
        var snapshotJson = JsonSerializer.Serialize(snapshot, jsonOptions);
        Assert.Contains("patientName", snapshotJson);

        // Queue no-show: 2-point strike on the owner.
        await queue.TransitionAsync(entry.Id, "no-show", new AuditService(db, user: null));
        var strike = await db.NoShowStrikes.SingleAsync(s => s.AppointmentID == a.AppointmentID);
        Assert.Equal(2, strike.Points);
        Assert.Equal(NoShowStrikeKinds.QueueNoShow, strike.Kind);
        Assert.Equal(PatientUserId, strike.UserID);
    }
}
