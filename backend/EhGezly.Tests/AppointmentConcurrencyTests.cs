using System.Data.Common;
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
/// Round 2B: real file-backed SQLite (WAL, busy_timeout, triggers) — DB-level overlap
/// enforcement and the parallel-booking race that the app-level check alone cannot win.
/// </summary>
public class AppointmentConcurrencyTests
{
    private static async Task<string> ScalarAsync(DbConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync();
        return Convert.ToString(value) ?? "";
    }

    [Fact]
    public async Task SqlitePragmas_AreAppliedOnAppManagedConnections()
    {
        using var t = new FileTestDb();
        await using var db = t.NewContext();
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        try
        {
            Assert.Equal("wal", (await ScalarAsync(connection, "PRAGMA journal_mode;")).ToLowerInvariant());
            Assert.Equal("1", await ScalarAsync(connection, "PRAGMA synchronous;")); // NORMAL
            Assert.Equal("5000", await ScalarAsync(connection, "PRAGMA busy_timeout;"));
            Assert.Equal("1", await ScalarAsync(connection, "PRAGMA foreign_keys;"));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        // WAL sidecars appear next to the database while it is in use.
        Assert.True(File.Exists(t.Path + "-wal"), "expected a -wal sidecar file");
        Assert.True(File.Exists(t.Path + "-shm"), "expected a -shm sidecar file");
    }

    [Fact]
    public async Task ConcurrentBookings_SameSlot_ExactlyOneSucceeds_PerRound()
    {
        using var t = new FileTestDb();
        var date = CairoTime.Today.AddDays(2);
        var sid = await SessionIdAsync(t, Doctor1, Clinic1, date);

        // Three independent rounds on fresh slots: 8 parallel receptionist bookings each.
        foreach (var start in new[] { 9 * 60, 10 * 60, 11 * 60 })
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
            {
                await gate.Task;
                await using var db = t.NewContext();
                var ctrl = As(new AppointmentsController(db), ReceptionUserId, "Receptionist");
                var result = await Result(await ctrl.Book(new BookDto
                {
                    SessionID = sid,
                    StartMinutes = start,
                    WalkInName = $"Concurrent {start}-{i}",
                    WalkInPhone = $"0111{start:D4}{i:D2}"
                }));
                return result.Status;
            })).ToArray();

            gate.SetResult();
            var statuses = await Task.WhenAll(tasks);

            Assert.Equal(1, statuses.Count(s => s == 200));
            Assert.Equal(7, statuses.Count(s => s == 409));
            Assert.DoesNotContain(statuses, s => s >= 500 || s == 0);

            await using var check = t.NewContext();
            var persisted = await check.Appointments.CountAsync(a =>
                a.SessionID == sid
                && a.AppointmentTime == new TimeOnly(start / 60, start % 60)
                && Lookup.Occupying.Contains(a.BookingStatusID));
            Assert.Equal(1, persisted);
        }
    }

    [Fact]
    public async Task ConcurrentDirectInserts_SameSlot_RejectedByTrigger_NotByLocking()
    {
        using var t = new FileTestDb();
        var date = CairoTime.Today.AddDays(5);
        var sid = await SessionIdAsync(t, Doctor1, Clinic1, date);

        // Three rounds x 8 parallel single-statement inserts on the same slot. Because each
        // INSERT is autocommit, SQLite serializes them via busy_timeout instead of failing with
        // a stale snapshot — so every loser must be rejected by the trigger (appointment_overlap),
        // which is what proves the DB guard itself works rather than merely a 409 from the app.
        foreach (var start in new[] { 8 * 60, 12 * 60, 15 * 60 })
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                try
                {
                    await InsertAsync(t, date, sid, start, 30);
                    return "ok";
                }
                catch (DbUpdateException ex)
                {
                    return ex.InnerException?.Message ?? ex.Message;
                }
            })).ToArray();

            gate.SetResult();
            var outcomes = await Task.WhenAll(tasks);

            Assert.Equal(1, outcomes.Count(o => o == "ok"));
            var rejected = outcomes.Where(o => o != "ok").ToArray();
            Assert.Equal(7, rejected.Length);
            Assert.All(rejected, message =>
            {
                Assert.Contains("appointment_overlap", message);
                Assert.DoesNotContain("locked", message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("busy", message, StringComparison.OrdinalIgnoreCase);
            });
        }

        await using var check = t.NewContext();
        Assert.Equal(3, await check.Appointments.CountAsync(a => a.SessionID == sid));
    }

    [Fact]
    public async Task AppointmentOverlapTrigger_EnforcesIntervalsAtDatabaseLevel()
    {
        using var t = new FileTestDb();
        var date = CairoTime.Today.AddDays(3);
        var sid = await SessionIdAsync(t, Doctor1, Clinic1, date);

        // Baseline (unaligned) 09:10–09:40.
        var baseline = await InsertAsync(t, date, sid, 9 * 60 + 10, 30);
        Assert.True(baseline > 0);

        // Overlapping variants are rejected by the trigger with appointment_overlap.
        await AssertRejectedAsync(t, date, sid, 9 * 60 + 10, 30); // exact duplicate
        await AssertRejectedAsync(t, date, sid, 9 * 60, 20);      // partial overlap at start
        await AssertRejectedAsync(t, date, sid, 9 * 60 + 30, 30); // partial overlap at end
        await AssertRejectedAsync(t, date, sid, 9 * 60 + 20, 10); // fully contained
        await AssertRejectedAsync(t, date, sid, 9 * 60, 60);      // fully enclosing

        // Adjacent (half-open intervals) and non-overlapping rows are allowed.
        await InsertAsync(t, date, sid, 9 * 60 + 40, 30); // right after
        await InsertAsync(t, date, sid, 8 * 60 + 40, 30); // right before
        await InsertAsync(t, date, sid, 16 * 60, 30);     // elsewhere in the day

        // Same time, different doctor AND different patient: allowed (patient overlap
        // trigger since Round 8 rejects the same patient double-booked across doctors).
        var sid3 = await SessionIdAsync(t, Doctor3, Clinic1, date);
        await InsertAsync(t, date, sid3, 9 * 60 + 10, 30, doctorId: Doctor3, patientId: PatientSonId);

        // Non-blocking status (Cancelled) never conflicts.
        await InsertAsync(t, date, sid, 12 * 60, 30, Lookup.Cancelled);
        await InsertAsync(t, date, sid, 12 * 60, 30, Lookup.Cancelled);
        await InsertAsync(t, date, sid, 12 * 60 + 15, 30, Lookup.Confirmed); // overlaps cancelled only
    }

    [Fact]
    public async Task AppointmentOverlapTrigger_UpdateRules()
    {
        using var t = new FileTestDb();
        var date = CairoTime.Today.AddDays(4);
        var sid = await SessionIdAsync(t, Doctor1, Clinic1, date);

        var first = await InsertAsync(t, date, sid, 13 * 60, 30);       // 13:00–13:30
        var second = await InsertAsync(t, date, sid, 14 * 60, 30);      // 14:00–14:30

        // Moving onto an overlapping time is rejected.
        await AssertRejectedAsync(t, () => UpdateAsync(t, second, time: new TimeOnly(13, 15)));

        // Adjacent time is allowed.
        await UpdateAsync(t, second, time: new TimeOnly(13, 30));
        Assert.Equal(new TimeOnly(13, 30), await TimeOfAsync(t, second));

        // Occupying status change on the same row is allowed (self is excluded).
        await UpdateAsync(t, second, statusId: Lookup.CheckedIn);
        Assert.Equal(Lookup.CheckedIn, await StatusOfAsync(t, second));

        // Non-blocking status can overlap (cancel while overlapping the other row).
        await UpdateAsync(t, second, time: new TimeOnly(13, 15), statusId: Lookup.Cancelled);
        Assert.Equal(Lookup.Cancelled, await StatusOfAsync(t, second));

        // Reactivating the cancelled overlapping row is rejected.
        await AssertRejectedAsync(t, () => UpdateAsync(t, second, statusId: Lookup.Confirmed));

        // The untouched baseline row is intact.
        Assert.Equal(Lookup.Confirmed, await StatusOfAsync(t, first));
    }

    // ---- helpers ----

    private static async Task<int> SessionIdAsync(FileTestDb t, int doctorId, int clinicId, DateOnly date)
    {
        await using var db = t.NewContext();
        return await db.DoctorSessions
            .Where(s => s.DoctorID == doctorId && s.ClinicID == clinicId
                        && s.SessionDate == date && s.IsActive)
            .OrderBy(s => s.StartTime)
            .Select(s => s.SessionID)
            .FirstAsync();
    }

    private static async Task<int> InsertAsync(
        FileTestDb t, DateOnly date, int sessionId, int startMinutes, int duration,
        int statusId = Lookup.Confirmed, int doctorId = Doctor1, int clinicId = Clinic1, int patientId = PatientSelfId)
    {
        await using var db = t.NewContext();
        var appointment = new Appointment
        {
            DoctorID = doctorId,
            ClinicID = clinicId,
            PatientID = patientId,
            BookedByUserID = PatientUserId,
            BookingStatusID = statusId,
            AppointmentDate = date,
            AppointmentTime = new TimeOnly(startMinutes / 60, startMinutes % 60),
            DurationMinutes = duration,
            ConsultationPrice = 450m,
            QueueNumber = null, // unique (SessionID, QueueNumber) since Round 8
            SessionID = sessionId
        };
        db.Appointments.Add(appointment);
        await db.SaveChangesAsync();
        return appointment.AppointmentID;
    }

    private static async Task AssertRejectedAsync(FileTestDb t, DateOnly date, int sessionId, int startMinutes, int duration)
    {
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() =>
            InsertAsync(t, date, sessionId, startMinutes, duration));
        Assert.Contains("appointment_overlap", ex.InnerException?.Message ?? ex.Message);
    }

    private static async Task AssertRejectedAsync(FileTestDb t, Func<Task> action)
    {
        var ex = await Assert.ThrowsAsync<DbUpdateException>(action);
        Assert.Contains("appointment_overlap", ex.InnerException?.Message ?? ex.Message);
    }

    private static async Task UpdateAsync(FileTestDb t, int appointmentId, TimeOnly? time = null, int? statusId = null)
    {
        await using var db = t.NewContext();
        var appointment = await db.Appointments.FirstAsync(a => a.AppointmentID == appointmentId);
        if (time is not null) appointment.AppointmentTime = time.Value;
        if (statusId is not null) appointment.BookingStatusID = statusId.Value;
        await db.SaveChangesAsync();
    }

    private static async Task<TimeOnly> TimeOfAsync(FileTestDb t, int appointmentId)
    {
        await using var db = t.NewContext();
        return await db.Appointments.Where(a => a.AppointmentID == appointmentId)
            .Select(a => a.AppointmentTime).FirstAsync();
    }

    private static async Task<int> StatusOfAsync(FileTestDb t, int appointmentId)
    {
        await using var db = t.NewContext();
        return await db.Appointments.Where(a => a.AppointmentID == appointmentId)
            .Select(a => a.BookingStatusID).FirstAsync();
    }
}
