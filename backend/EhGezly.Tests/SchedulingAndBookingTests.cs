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

public class SchedulingTests
{
    [Fact]
    public async Task DefaultSchedules_Generate30DaysOfSessions_Idempotently()
    {
        using var t = new TestDb();
        var db = t.Db;
        var today = CairoTime.Today;

        Assert.Equal(7, await db.DoctorSchedules.CountAsync(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.IsActive));
        Assert.Equal(30, await db.DoctorSessions.CountAsync(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate >= today));

        var again = await SchedulingService.SyncSessionsAsync(db);
        Assert.Equal(0, again.Added);
        Assert.Equal(0, again.Removed);
        Assert.Equal(30, await db.DoctorSessions.CountAsync(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate >= today));
    }

    [Fact]
    public async Task DayOffException_RemovesGeneratedSession_AndDeletingItRestoresTheSession()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(2);
        var ctrl = AdminSchedules(db);

        var (st, body) = await Result(await ctrl.AddException(new ScheduleExceptionDto
        {
            DoctorID = Doctor1, ClinicID = Clinic1, Date = date.ToString("yyyy-MM-dd"),
            IsAvailable = false, Reason = "إجازة"
        }));
        Assert.Equal(200, st);
        Assert.Equal(1, body!.Value.GetProperty("sync").GetProperty("removed").GetInt32());
        Assert.False(await db.DoctorSessions.AnyAsync(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date));
        // Other doctors are unaffected.
        Assert.True(await db.DoctorSessions.AnyAsync(s => s.DoctorID == Doctor3 && s.SessionDate == date));

        var exId = body.Value.GetProperty("exception").GetProperty("exceptionId").GetInt32();
        var (del, _) = await Result(await AdminSchedules(db).DeleteException(exId));
        Assert.Equal(200, del);
        Assert.True(await db.DoctorSessions.AnyAsync(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date));
    }

    [Fact]
    public async Task PartialBlockException_ShortensTheSessionStart()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(3);

        var (st, body) = await Result(await AdminSchedules(db).AddException(new ScheduleExceptionDto
        {
            DoctorID = Doctor1, ClinicID = Clinic1, Date = date.ToString("yyyy-MM-dd"),
            StartTime = "09:00", EndTime = "13:00", IsAvailable = false, Reason = "مؤتمر صباحي"
        }));
        Assert.Equal(200, st);
        Assert.Equal(1, body!.Value.GetProperty("sync").GetProperty("added").GetInt32());
        Assert.Equal(1, body.Value.GetProperty("sync").GetProperty("removed").GetInt32());

        var session = await db.DoctorSessions.AsNoTracking()
            .SingleAsync(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date);
        Assert.Equal(new TimeOnly(13, 0), session.StartTime);
        Assert.Equal(new TimeOnly(21, 0), session.EndTime);
        Assert.Equal(16, session.MaxPatients); // 8 hours * 2 slots/hour
    }

    [Fact]
    public async Task DeactivatingSchedule_RemovesSessions_AndExtraShiftExceptionAddsOne()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(4);

        var schedule = await db.DoctorSchedules.AsNoTracking().FirstAsync(s =>
            s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.DayOfWeek == (byte)date.DayOfWeek);
        var (del, _) = await Result(await AdminSchedules(db).DeleteSchedule(schedule.ScheduleID));
        Assert.Equal(200, del);
        Assert.False(await db.DoctorSessions.AnyAsync(s => s.DoctorID == Doctor1 && s.SessionDate == date));

        var (st, _) = await Result(await AdminSchedules(db).AddException(new ScheduleExceptionDto
        {
            DoctorID = Doctor1, ClinicID = Clinic1, Date = date.ToString("yyyy-MM-dd"),
            StartTime = "18:00", EndTime = "21:00", IsAvailable = true, Reason = "وردية إضافية"
        }));
        Assert.Equal(200, st);

        var session = await db.DoctorSessions.AsNoTracking()
            .SingleAsync(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date);
        Assert.Equal(new TimeOnly(18, 0), session.StartTime);
        Assert.Equal(new TimeOnly(21, 0), session.EndTime);
        Assert.Equal(6, session.MaxPatients);
        Assert.Null(session.ScheduleID); // extra shifts are not tied to a weekly rule
    }

    [Fact]
    public async Task ScheduleOverlap_AcrossClinics_IsRejected_AndValidationRuns()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (added, _) = await Result(await Admin(db).AddAssignment(new AssignmentDto
        {
            DoctorID = Doctor1, ClinicID = 2, Price = 300, DurationMinutes = 30
        }));
        Assert.Equal(200, added);

        var day = (int)CairoTime.Today.AddDays(1).DayOfWeek;
        var (overlap, overlapBody) = await Result(await AdminSchedules(db).CreateSchedule(new ScheduleDto
        {
            DoctorID = Doctor1, ClinicID = 2, DayOfWeek = day,
            StartTime = "10:00", EndTime = "12:00", SlotDurationMinutes = 30
        }));
        Assert.Equal(409, overlap);
        Assert.Contains("تعارض", overlapBody!.Value.GetProperty("error").GetString());

        var (badRange, _) = await Result(await AdminSchedules(db).CreateSchedule(new ScheduleDto
        {
            DoctorID = Doctor1, ClinicID = 2, DayOfWeek = day,
            StartTime = "22:00", EndTime = "21:00", SlotDurationMinutes = 30
        }));
        Assert.Equal(400, badRange);

        // Adjacent (not overlapping) shift is accepted and generates sessions immediately.
        var (ok, okBody) = await Result(await AdminSchedules(db).CreateSchedule(new ScheduleDto
        {
            DoctorID = Doctor1, ClinicID = 2, DayOfWeek = day,
            StartTime = "21:00", EndTime = "23:00", SlotDurationMinutes = 30
        }));
        Assert.Equal(200, ok);
        Assert.True(okBody!.Value.GetProperty("sync").GetProperty("added").GetInt32() >= 4);

        var (badAssignment, _) = await Result(await AdminSchedules(db).CreateSchedule(new ScheduleDto
        {
            DoctorID = Doctor1, ClinicID = 3, DayOfWeek = day,
            StartTime = "09:00", EndTime = "12:00", SlotDurationMinutes = 30
        }));
        Assert.Equal(400, badAssignment);
    }

    [Fact]
    public async Task SchedulesRead_IsScopedToDoctorAndReceptionistClinics()
    {
        using var t = new TestDb();
        var db = t.Db;

        var (st, body) = await Result(await Schedules(db, DoctorUserId, "Doctor").List(null, null));
        Assert.Equal(200, st);
        Assert.Equal(7, body!.Value.GetProperty("schedules").GetArrayLength());
        Assert.All(body.Value.GetProperty("schedules").EnumerateArray(),
            s => Assert.Equal(Doctor1, s.GetProperty("doctorId").GetInt32()));

        var (rs, rbody) = await Result(await Schedules(db, ReceptionUserId, "Receptionist").List(null, null));
        Assert.Equal(200, rs);
        Assert.True(rbody!.Value.GetProperty("schedules").GetArrayLength() >= 7);
        Assert.All(rbody.Value.GetProperty("schedules").EnumerateArray(),
            s => Assert.Equal(Clinic1, s.GetProperty("clinicId").GetInt32()));
    }
}

public class BookingTests
{
    private static Task<int> SessionId(AppDbContext db, int doctorId, int clinicId, DateOnly date) =>
        db.DoctorSessions.AsNoTracking()
            .Where(s => s.DoctorID == doctorId && s.ClinicID == clinicId && s.SessionDate == date && s.IsActive)
            .Select(s => s.SessionID).FirstAsync();

    [Fact]
    public async Task Booking_ValidatesSlotAlignment_Past_Overlap_AndCapacity()
    {
        using var t = new TestDb();
        var db = t.Db;
        var today = CairoTime.Today;
        var date = today.AddDays(1);
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        var ctrl = Appointments(db, PatientUserId, "Patient");

        // Outside session hours / misaligned
        Assert.Equal(400, (await Result(await ctrl.Book(new BookDto { SessionID = sid, StartMinutes = 8 * 60, PatientID = PatientSelfId }))).Status);
        Assert.Equal(400, (await Result(await ctrl.Book(new BookDto { SessionID = sid, StartMinutes = 9 * 60 + 10, PatientID = PatientSelfId }))).Status);

        // Valid booking → Confirmed (cash at clinic), queue 1
        var (st, body) = await Result(await ctrl.Book(new BookDto { SessionID = sid, StartMinutes = 9 * 60, PatientID = PatientSelfId }));
        Assert.Equal(200, st);
        Assert.Equal("Confirmed", body!.Value.GetProperty("status").GetString());
        Assert.Equal(1, body.Value.GetProperty("queueNumber").GetInt32());
        Assert.False(body.Value.GetProperty("paid").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.Value.GetProperty("paymentStatus").ValueKind);

        // Same doctor + same slot is rejected (overlap / duplicate)
        var (dup, _) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid, StartMinutes = 9 * 60, PatientID = PatientSonId }));
        Assert.Equal(409, dup);

        // Same patient, same time, another doctor → patient overlap rejected
        var sid3 = await SessionId(db, Doctor3, Clinic1, date);
        var (pOverlap, pBody) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid3, StartMinutes = 9 * 60, PatientID = PatientSelfId }));
        Assert.Equal(409, pOverlap);
        Assert.Contains("المريض", pBody!.Value.GetProperty("error").GetString());

        // Another family member can take that slot; queue numbers are per session.
        var (son, sonBody) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid3, StartMinutes = 9 * 60, PatientID = PatientSonId }));
        Assert.Equal(200, son);
        Assert.Equal(1, sonBody!.Value.GetProperty("queueNumber").GetInt32());

        // Past session is rejected
        var past = new DoctorSession
        {
            DoctorID = Doctor1, ClinicID = Clinic1, SessionDate = today.AddDays(-1),
            StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(21, 0), MaxPatients = 20, IsActive = true
        };
        db.DoctorSessions.Add(past);
        await db.SaveChangesAsync();
        var (pPast, pastBody) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = past.SessionID, StartMinutes = 10 * 60, PatientID = PatientSelfId }));
        Assert.Equal(400, pPast);
        Assert.Contains("الماضي", pastBody!.Value.GetProperty("error").GetString());

        // Session capacity
        var date5 = today.AddDays(5);
        var sid5 = await SessionId(db, Doctor1, Clinic1, date5);
        var session = await db.DoctorSessions.FirstAsync(s => s.SessionID == sid5);
        session.MaxPatients = 1;
        await db.SaveChangesAsync();
        var (c1, _) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid5, StartMinutes = 10 * 60, PatientID = PatientSelfId }));
        Assert.Equal(200, c1);
        var (c2, cBody) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid5, StartMinutes = 10 * 60 + 30, PatientID = PatientSonId }));
        Assert.Equal(409, c2);
        Assert.Contains("اكتمل", cBody!.Value.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Booking_RejectsDoctorOverlap_EvenWithUnalignedExistingAppointment()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(6);
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        // Simulate legacy/imported unaligned appointment 09:10–09:40.
        db.Appointments.Add(new Appointment
        {
            DoctorID = Doctor1, ClinicID = Clinic1, PatientID = PatientSonId, BookedByUserID = PatientUserId,
            BookingStatusID = Lookup.Confirmed, AppointmentDate = date,
            AppointmentTime = new TimeOnly(9, 10), DurationMinutes = 30, ConsultationPrice = 450,
            QueueNumber = 1, SessionID = sid
        });
        await db.SaveChangesAsync();

        var (st, body) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid, StartMinutes = 9 * 60 + 30, PatientID = PatientSelfId }));
        Assert.Equal(409, st);
        Assert.Contains("الطبيب", body!.Value.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Booking_OnlineHold_IsNotAllowedForReceptionist()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(1);
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        var (st, _) = await Result(await Appointments(db, ReceptionUserId, "Receptionist").Book(new BookDto
        {
            SessionID = sid, StartMinutes = 9 * 60, WalkInName = "مريض مباشر", WalkInPhone = "01000009999",
            PaymentMethod = "Online"
        }));
        Assert.Equal(400, st);
    }

    [Fact]
    public async Task Reschedule_CreatesLinkedChain_AndFreesOriginalSlot()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(7);
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        var ctrl = Appointments(db, PatientUserId, "Patient");

        var (b, b1) = await Result(await ctrl.Book(new BookDto { SessionID = sid, StartMinutes = 9 * 60, PatientID = PatientSelfId }));
        Assert.Equal(200, b);
        var firstId = b1!.Value.GetProperty("id").GetInt32();

        var (r1, r1b) = await Result(await ctrl.Reschedule(firstId, new RescheduleDto { SessionID = sid, StartMinutes = 10 * 60 }));
        Assert.Equal(200, r1);
        var secondId = r1b!.Value.GetProperty("id").GetInt32();
        Assert.Equal(firstId, r1b.Value.GetProperty("rescheduledFromId").GetInt32());

        var (r2, r2b) = await Result(await ctrl.Reschedule(secondId, new RescheduleDto { SessionID = sid, StartMinutes = 11 * 60 }));
        Assert.Equal(200, r2);
        Assert.Equal(secondId, r2b!.Value.GetProperty("rescheduledFromId").GetInt32());

        // Original slot is free again for another patient family member.
        var (rebook, _) = await Result(await ctrl.Book(new BookDto { SessionID = sid, StartMinutes = 9 * 60, PatientID = PatientSonId }));
        Assert.Equal(200, rebook);

        // A rescheduled appointment can no longer be rescheduled or cancelled directly.
        Assert.Equal(400, (await Result(await ctrl.Reschedule(firstId, new RescheduleDto { SessionID = sid, StartMinutes = 12 * 60 }))).Status);
        Assert.Equal(400, (await Result(await ctrl.ChangeStatus(firstId, new StatusDto { Status = "Cancelled" }))).Status);
    }
}
