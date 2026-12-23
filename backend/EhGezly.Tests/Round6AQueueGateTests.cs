using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>
/// Gate 1 evidence: repeated file-backed concurrency, deterministic ordering and
/// terminal-state exclusion against the real migrations and independent connections.
/// </summary>
public sealed class Round6AQueueGateTests
{
    private static AuditService Audit(AppDbContext db, int userId = ReceptionUserId, string role = "Receptionist") =>
        new(db, new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId.ToString()),
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, role)
        }, "test")));

    private static async Task<int> TodaySession(AppDbContext db) =>
        await db.DoctorSessions.Where(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1 &&
            x.SessionDate == CairoTime.Today && x.IsActive).Select(x => x.SessionID).FirstAsync();

    private static async Task<int> Appointment(AppDbContext db, int sessionId, int patientId, int start,
        int status = Lookup.Confirmed)
    {
        var session = await db.DoctorSessions.Include(x => x.DoctorClinic).SingleAsync(x => x.SessionID == sessionId);
        var appointment = new Appointment
        {
            DoctorID = session.DoctorID, ClinicID = session.ClinicID, PatientID = patientId,
            BookedByUserID = PatientUserId, BookingStatusID = status, AppointmentDate = session.SessionDate,
            AppointmentTime = new TimeOnly(start / 60, start % 60),
            DurationMinutes = session.DoctorClinic.ConsultationDurationMinutes,
            ConsultationPrice = session.DoctorClinic.ConsultationPrice, QueueNumber = start, SessionID = sessionId
        };
        db.Appointments.Add(appointment);
        await db.SaveChangesAsync();
        return appointment.AppointmentID;
    }

    private static async Task<T[]> ParallelAsync<T>(int count, Func<Task<T>> action)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            return await action();
        })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task EightParallelCheckInsForDifferentAppointmentsIssueSequentialTickets(int round)
    {
        using var file = new FileTestDb();
        int session;
        var ids = new List<int>();
        await using (var setup = file.NewContext())
        {
            session = await TodaySession(setup);
            for (var i = 0; i < 8; i++)
                ids.Add(await Appointment(setup, session, i % 2 == 0 ? PatientSelfId : PatientSonId,
                    9 * 60 + i * 30 + round * 0));
        }

        var results = await ParallelAsync(8, async () =>
        {
            await using var db = new AppDbContext(file.Options);
            var id = ids[Interlocked.Increment(ref _cursor) % 8];
            try { return (Entry: await new QueueService(db, TimeProvider.System).CheckInAsync(id, Audit(db)), Error: ""); }
            catch (Exception ex) { return (Entry: (QueueEntry?)null, Error: $"{ex.GetType().Name}:{ex.Message}"); }
        });

        Assert.DoesNotContain(results, x => x.Error != "");
        var tickets = results.Select(x => x.Entry!.TicketNumber).OrderBy(x => x).ToArray();
        Assert.Equal(Enumerable.Range(1, 8).ToArray(), tickets);
        await using var check = file.NewContext();
        Assert.Equal(8, await check.QueueEntries.CountAsync());
        Assert.Equal(8, await check.AuditLogs.CountAsync(x => x.Action == AuditActions.QueueTicketIssued));
        Assert.True(round > 0);
    }

    private static int _cursor = -1;

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task ConcurrentCallNextCallsAtMostOnePatient(int round)
    {
        using var file = new FileTestDb();
        int session;
        await using (var setup = file.NewContext())
        {
            session = await TodaySession(setup);
            foreach (var id in new[]
                     {
                         await Appointment(setup, session, PatientSelfId, 9 * 60),
                         await Appointment(setup, session, PatientSonId, 10 * 60)
                     })
                await new QueueService(setup, TimeProvider.System).CheckInAsync(id, Audit(setup));
            await new QueueService(setup, TimeProvider.System).SetStateAsync(session, "open", Audit(setup));
        }

        var results = await ParallelAsync(2, async () =>
        {
            await using var db = new AppDbContext(file.Options);
            try { return (Entry: await new QueueService(db, TimeProvider.System).CallNextAsync(session, Audit(db)), Error: ""); }
            catch (Exception ex) { return (Entry: (QueueEntry?)null, Error: ex.Message); }
        });

        var successes = results.Where(x => x.Entry is not null).Select(x => x.Entry!).ToList();
        Assert.NotEmpty(successes);
        Assert.Single(successes.Select(x => x.Id).Distinct());
        await using var check = file.NewContext();
        Assert.Equal(1, await check.QueueEntries.CountAsync(x => x.Status == ClinicQueueStates.Called));
        Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.Action == AuditActions.QueuePatientCalled));
        Assert.True(round > 0);
    }

    [Fact]
    public async Task ConcurrentStartAcrossTwoSessionsAllowsOnlyOneActiveConsultation()
    {
        using var file = new FileTestDb();
        int sessionA, sessionB, entryA, entryB;
        await using (var setup = file.NewContext())
        {
            sessionA = await TodaySession(setup);
            var second = new DoctorSession
            {
                DoctorID = Doctor1, ClinicID = Clinic1, SessionDate = CairoTime.Today,
                StartTime = new TimeOnly(13, 0), EndTime = new TimeOnly(14, 0), IsActive = true
            };
            setup.DoctorSessions.Add(second);
            await setup.SaveChangesAsync();
            sessionB = second.SessionID;
            var a = await Appointment(setup, sessionA, PatientSelfId, 9 * 60);
            var b = await Appointment(setup, sessionB, PatientSonId, 13 * 60);
            var service = new QueueService(setup, TimeProvider.System);
            entryA = (await service.CheckInAsync(a, Audit(setup))).Id;
            entryB = (await service.CheckInAsync(b, Audit(setup))).Id;
            await service.SetStateAsync(sessionA, "open", Audit(setup));
            await service.SetStateAsync(sessionB, "open", Audit(setup));
            // The production index permits only one Called per doctor; this test exercises the
            // service-level guard that must hold even when two sessions are already called.
            await setup.Database.ExecuteSqlRawAsync("DROP INDEX IX_QueueEntries_DoctorId_Status;");
            await setup.QueueEntries.Where(x => x.Id == entryA || x.Id == entryB)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ClinicQueueStates.Called));
        }

        var results = await ParallelAsync(2, async () =>
        {
            await using var db = new AppDbContext(file.Options);
            var id = Interlocked.Increment(ref _cursor) % 2 == 0 ? entryA : entryB;
            try { return (Entry: await new QueueService(db, TimeProvider.System).TransitionAsync(id, "start", Audit(db)), Error: ""); }
            catch (Exception ex) { return (Entry: (QueueEntry?)null, Error: ex.Message); }
        });

        Assert.Single(results, x => x.Entry is not null);
        Assert.Single(results, x => x.Error is "doctor_consultation_active" or "queue_concurrency_conflict");
        await using var check = file.NewContext();
        Assert.Equal(1, await check.QueueEntries.CountAsync(x => x.Status == ClinicQueueStates.InConsultation));
        Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.Action == AuditActions.ConsultationStarted));
    }

    [Fact]
    public async Task ConcurrentCompletionCompletesAndAuditsOnce()
    {
        using var file = new FileTestDb();
        int entryId;
        await using (var setup = file.NewContext())
        {
            var session = await TodaySession(setup);
            var appointment = await Appointment(setup, session, PatientSelfId, 9 * 60);
            var service = new QueueService(setup, TimeProvider.System);
            var entry = await service.CheckInAsync(appointment, Audit(setup));
            entryId = entry.Id;
            await service.SetStateAsync(session, "open", Audit(setup));
            var called = await service.CallNextAsync(session, Audit(setup));
            await service.TransitionAsync(called.Id, "start", Audit(setup));
        }

        var results = await ParallelAsync(2, async () =>
        {
            await using var db = new AppDbContext(file.Options);
            try { return (Entry: await new QueueService(db, TimeProvider.System).TransitionAsync(entryId, "complete", Audit(db)), Error: ""); }
            catch (Exception ex) { return (Entry: (QueueEntry?)null, Error: ex.Message); }
        });

        Assert.Single(results, x => x.Entry is not null);
        await using var check = file.NewContext();
        Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.Action == AuditActions.ConsultationCompleted));
        Assert.Equal(1, await check.Notifications.CountAsync(x => x.RelatedAppointmentID != null && x.Body.Contains("Completed")));
        Assert.Equal(ClinicQueueStates.Completed,
            await check.QueueEntries.Where(x => x.Id == entryId).Select(x => x.Status).SingleAsync());
    }

    [Fact]
    public async Task ConcurrentPauseAndCallNextSerializeToAValidOutcome()
    {
        using var file = new FileTestDb();
        int session;
        await using (var setup = file.NewContext())
        {
            session = await TodaySession(setup);
            foreach (var id in new[]
                     {
                         await Appointment(setup, session, PatientSelfId, 9 * 60),
                         await Appointment(setup, session, PatientSonId, 10 * 60)
                     })
                await new QueueService(setup, TimeProvider.System).CheckInAsync(id, Audit(setup));
            await new QueueService(setup, TimeProvider.System).SetStateAsync(session, "open", Audit(setup));
        }

        var results = await ParallelAsync(2, async () =>
        {
            await using var db = new AppDbContext(file.Options);
            var service = new QueueService(db, TimeProvider.System);
            try
            {
                if (Interlocked.Increment(ref _cursor) % 2 == 0)
                    return (Kind: "pause", Error: "", EntryId: (int?)null,
                        Queue: await service.SetStateAsync(session, "pause", Audit(db)));
                var entry = await service.CallNextAsync(session, Audit(db));
                return (Kind: "call", Error: "", EntryId: (int?)entry.Id, Queue: (SessionQueue?)null);
            }
            catch (Exception ex)
            {
                return (Kind: "failed", Error: ex.Message, EntryId: (int?)null, Queue: (SessionQueue?)null);
            }
        });

        Assert.DoesNotContain(results, x => x.Error is not ("" or "queue_not_open" or "queue_concurrency_conflict"));
        await using var check = file.NewContext();
        var queue = await check.SessionQueues.SingleAsync(x => x.DoctorSessionId == session);
        Assert.Equal(ClinicQueueStates.Paused, queue.Status);
        var called = await check.QueueEntries.CountAsync(x => x.Status == ClinicQueueStates.Called);
        Assert.Contains(called, new[] { 0, 1 });
        Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.Action == AuditActions.QueuePaused));
    }

    [Fact]
    public async Task TerminalAndServingEntriesAreExcludedFromPatientsAhead_AndReturnKeepsTicket()
    {
        using var file = new FileTestDb();
        int session, ticket3, ticket5;
        await using (var setup = file.NewContext())
        {
            session = await TodaySession(setup);
            var ids = new List<int>();
            for (var i = 0; i < 5; i++)
                ids.Add(await Appointment(setup, session, i % 2 == 0 ? PatientSelfId : PatientSonId, 9 * 60 + i * 30));
            var service = new QueueService(setup, TimeProvider.System);
            var entries = new List<QueueEntry>();
            foreach (var id in ids) entries.Add(await service.CheckInAsync(id, Audit(setup)));
            ticket3 = entries[2].Id;
            ticket5 = entries[4].Id;
            await setup.QueueEntries.Where(x => x.Id == entries[0].Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ClinicQueueStates.Completed));
            await setup.QueueEntries.Where(x => x.Id == entries[1].Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ClinicQueueStates.InConsultation));
            await setup.QueueEntries.Where(x => x.Id == entries[2].Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ClinicQueueStates.Skipped));
        }

        await using (var db = file.NewContext())
        {
            var service = new QueueService(db, TimeProvider.System);
            var snapshot = await service.SnapshotAsync(session, appointmentId:
                await db.QueueEntries.Where(x => x.Id == ticket5).Select(x => x.AppointmentId).SingleAsync());
            var own = snapshot.GetType().GetProperty("own")!.GetValue(snapshot)!;
            Assert.Equal(1, (int)own.GetType().GetProperty("patientsAhead")!.GetValue(own)!);
            Assert.Equal(2, (int?)snapshot.GetType().GetProperty("currentTicketNumber")!.GetValue(snapshot) ?? 0);

            await service.TransitionAsync(ticket3, "return", Audit(db));
            var returned = await db.QueueEntries.AsNoTracking().SingleAsync(x => x.Id == ticket3);
            Assert.Equal(ClinicQueueStates.Waiting, returned.Status);
            Assert.Equal(3, returned.TicketNumber);

            var after = await service.SnapshotAsync(session, appointmentId:
                await db.QueueEntries.Where(x => x.Id == ticket5).Select(x => x.AppointmentId).SingleAsync());
            var ownAfter = after.GetType().GetProperty("own")!.GetValue(after)!;
            Assert.Equal(2, (int)ownAfter.GetType().GetProperty("patientsAhead")!.GetValue(ownAfter)!);
        }
    }
}
