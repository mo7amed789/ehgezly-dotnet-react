using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// Schedule ownership: the doctor (not the platform admin) manages their
/// weekly schedule exceptions from their own portal; sessions regenerate
/// automatically. Admin sessions are supervision only.
public class DoctorScheduleOwnershipTests
{
    private static DoctorScheduleExceptionsController AsDoctor(AppDbContext db, int userId) =>
        As(new DoctorScheduleExceptionsController(db), userId, "Doctor");

    [Fact]
    public async Task Doctor_AddsDayOff_SessionsRegenerate_OtherDoctorCannotDelete()
    {
        using var t = new TestDb();
        var db = t.Db;
        // A future date inside the 30-day generation window with a session.
        var session = await db.DoctorSessions
            .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 &&
                        s.SessionDate > CairoTime.Today.AddDays(2))
            .OrderBy(s => s.SessionDate).FirstAsync();
        var date = session.SessionDate;

        var (status, body) = await Result(await AsDoctor(db, DoctorUserId).Add(
            new ScheduleExceptionDto
            {
                DoctorID = 999, // client-supplied id must be ignored
                ClinicID = Clinic1,
                Date = date.ToString("yyyy-MM-dd"),
                IsAvailable = false,
                Reason = "إجازة"
            }));
        Assert.Equal(200, status);
        var exceptionId = body!.Value.GetProperty("exceptionId").GetInt32();

        db.ChangeTracker.Clear();
        var ex = await db.DoctorScheduleExceptions.SingleAsync(e => e.ExceptionID == exceptionId);
        Assert.Equal(Doctor1, ex.DoctorID);
        // The day's generated session is gone or closed for booking.
        Assert.False(await db.DoctorSessions.AnyAsync(s =>
            s.DoctorID == Doctor1 && s.ClinicID == Clinic1 &&
            s.SessionDate == date && s.IsBookable && s.IsActive));

        // Another doctor cannot delete someone else's exception.
        var otherDoctorUser = await db.Doctors
            .Where(d => d.DoctorID != Doctor1 && d.IsActive)
            .Select(d => d.UserID).FirstAsync();
        var (delStatus, _) = await Result(
            await AsDoctor(db, otherDoctorUser).Delete(exceptionId));
        Assert.Equal(404, delStatus);
        Assert.True(await db.DoctorScheduleExceptions
            .AnyAsync(e => e.ExceptionID == exceptionId));

        // The owner can; sessions come back.
        var (ownDel, _) = await Result(
            await AsDoctor(db, DoctorUserId).Delete(exceptionId));
        Assert.Equal(200, ownDel);
        db.ChangeTracker.Clear();
        Assert.True(await db.DoctorSessions.AnyAsync(s =>
            s.DoctorID == Doctor1 && s.ClinicID == Clinic1 &&
            s.SessionDate == date && s.IsBookable));
    }

    [Fact]
    public async Task Doctor_ExtraShift_GeneratesSession_DeletingExceptionRemovesIt()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(10);
        // Clear that day first so the extra shift is the only session source.
        var (offStatus, offBody) = await Result(await AsDoctor(db, DoctorUserId).Add(
            new ScheduleExceptionDto
            {
                ClinicID = Clinic1, Date = date.ToString("yyyy-MM-dd"),
                IsAvailable = false, Reason = "إغلاق"
            }));
        Assert.Equal(200, offStatus);
        var offId = offBody!.Value.GetProperty("exceptionId").GetInt32();
        db.ChangeTracker.Clear();
        Assert.False(await db.DoctorSessions.AnyAsync(s =>
            s.DoctorID == Doctor1 && s.ClinicID == Clinic1 &&
            s.SessionDate == date && s.IsBookable && s.IsActive));
        var (delOff, _) = await Result(await AsDoctor(db, DoctorUserId).Delete(offId));
        Assert.Equal(200, delOff);

        var (status, body) = await Result(await AsDoctor(db, DoctorUserId).Add(
            new ScheduleExceptionDto
            {
                ClinicID = Clinic1, Date = date.ToString("yyyy-MM-dd"),
                StartTime = "06:00", EndTime = "07:30",
                IsAvailable = true, Reason = "وردية إضافية"
            }));
        Assert.Equal(200, status);
        var exceptionId = body!.Value.GetProperty("exceptionId").GetInt32();

        db.ChangeTracker.Clear();
        var extra = await db.DoctorSessions.FirstOrDefaultAsync(s =>
            s.DoctorID == Doctor1 && s.ClinicID == Clinic1 &&
            s.SessionDate == date && s.SourceExceptionID == exceptionId);
        Assert.NotNull(extra);
        Assert.True(extra!.IsBookable);

        var (delStatus, _) = await Result(
            await AsDoctor(db, DoctorUserId).Delete(exceptionId));
        Assert.Equal(200, delStatus);
        db.ChangeTracker.Clear();
        // No orphaned extra-shift session left behind.
        Assert.False(await db.DoctorSessions.AnyAsync(s =>
            s.SourceExceptionID == exceptionId && s.IsBookable && s.IsActive));
    }

    [Fact]
    public async Task Doctor_CannotAddExceptionForClinicTheyDoNotWorkAt()
    {
        using var t = new TestDb();
        var db = t.Db;
        var foreignClinic = await db.Clinics
            .Where(c => !db.DoctorClinics.Any(dc =>
                dc.DoctorID == Doctor1 && dc.ClinicID == c.ClinicID && dc.IsActive))
            .Select(c => c.ClinicID).FirstOrDefaultAsync();
        if (foreignClinic == 0) return; // seed has a single clinic; nothing to prove
        var (status, _) = await Result(await AsDoctor(db, DoctorUserId).Add(
            new ScheduleExceptionDto
            {
                ClinicID = foreignClinic,
                Date = CairoTime.Today.AddDays(5).ToString("yyyy-MM-dd"),
                IsAvailable = false
            }));
        Assert.Equal(400, status);
    }

    [Fact]
    public async Task Admin_CloseSession_KeepsBookings_StopsNewOnes()
    {
        using var t = new TestDb();
        var db = t.Db;
        var session = await db.DoctorSessions
            .Where(s => s.IsBookable && s.SessionDate > CairoTime.Today)
            .OrderBy(s => s.SessionDate).FirstAsync();
        var bookingsBefore = await db.Appointments
            .CountAsync(a => a.SessionID == session.SessionID);

        var (status, body) = await Result(
            await Admin(db).CloseSession(session.SessionID));
        Assert.Equal(200, status);
        Assert.True(body!.Value.GetProperty("ok").GetBoolean());

        db.ChangeTracker.Clear();
        var after = await db.DoctorSessions
            .FirstAsync(s => s.SessionID == session.SessionID);
        Assert.False(after.IsBookable);
        Assert.Equal(bookingsBefore, await db.Appointments
            .CountAsync(a => a.SessionID == session.SessionID));
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "session.closed"));
    }
}
