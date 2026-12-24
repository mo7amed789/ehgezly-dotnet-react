using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public sealed class Round6AQueueTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static AuditService Audit(AppDbContext db, int userId = ReceptionUserId, string role = "Receptionist") =>
        new(db, new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[] {
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId.ToString()),
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, role)
        }, "test")));

    private static async Task<(int Session, DateOnly Date)> TodaySession(AppDbContext db) =>
        (await db.DoctorSessions.Where(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1 && x.SessionDate == CairoTime.Today && x.IsActive)
            .Select(x => x.SessionID).FirstAsync(), CairoTime.Today);

    private static async Task<int> Appointment(AppDbContext db, int sessionId, int patientId, int start, int status = Lookup.Confirmed)
    {
        var session = await db.DoctorSessions.Include(x => x.DoctorClinic)
            .SingleAsync(x => x.SessionID == sessionId);
        var appointment = new Appointment
        {
            DoctorID = session.DoctorID, ClinicID = session.ClinicID, PatientID = patientId,
            BookedByUserID = PatientUserId, BookingStatusID = status, AppointmentDate = session.SessionDate,
            AppointmentTime = new TimeOnly(start / 60, start % 60), DurationMinutes = session.DoctorClinic.ConsultationDurationMinutes,
            ConsultationPrice = session.DoctorClinic.ConsultationPrice, QueueNumber = start, SessionID = sessionId
        };
        db.Appointments.Add(appointment);
        await db.SaveChangesAsync();
        return appointment.AppointmentID;
    }

    private static QueueWaitEstimateService Estimates(AppDbContext db, TimeProvider clock,
        QueueWaitEstimateOptions? options = null) => new(db,
        Microsoft.Extensions.Options.Options.Create(options ?? new QueueWaitEstimateOptions()), clock);

    private static async Task AddCompletedHistory(AppDbContext db, int sessionId, int queueId, DateTime now,
        params (double Minutes, int DaysAgo)[] samples)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            var (minutes, daysAgo) = samples[i];
            var appointmentId = await Appointment(db, sessionId, i % 2 == 0 ? PatientSelfId : PatientSonId, 16 * 60 + i * 30);
            var appointment = await db.Appointments.SingleAsync(x => x.AppointmentID == appointmentId);
            appointment.AppointmentDate = DateOnly.FromDateTime(now.Date.AddDays(-daysAgo));
            var completed = DateTime.SpecifyKind(now.AddDays(-daysAgo).AddMinutes(-i), DateTimeKind.Utc);
            var started = completed.AddMinutes(-minutes);
            db.QueueEntries.Add(new QueueEntry
            {
                SessionQueueId = queueId, DoctorId = Doctor1, AppointmentId = appointmentId,
                TicketNumber = i + 1, Status = ClinicQueueStates.Completed,
                JoinedAtUtc = started.AddMinutes(-5), ConsultationStartedAtUtc = started,
                ConsultationCompletedAtUtc = completed
            });
        }
        await db.SaveChangesAsync();
    }

    private static Task<long> QueueVersion(AppDbContext db, int sessionId) =>
        db.SessionQueues.Where(x => x.DoctorSessionId == sessionId).Select(x => x.Version).SingleAsync();

    private static string[] PropertyNames(JsonElement element) =>
        element.EnumerateObject().Select(x => x.Name).OrderBy(x => x).ToArray();

    [Fact]
    public async Task QueueLifecycle_CheckInCallConsultationCompletionAndStablePosition()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var ids = new List<int>();
        for (var i = 0; i < 4; i++) ids.Add(await Appointment(db, session, i % 2 == 0 ? PatientSelfId : PatientSonId, 9 * 60 + i * 60));
        var service = new QueueService(db, TimeProvider.System);
        var queue1 = await service.GetOrCreateAsync(session);
        var queue2 = await service.GetOrCreateAsync(session);
        Assert.Equal(queue1.Id, queue2.Id);
        Assert.Equal(ClinicQueueStates.NotStarted, queue2.Status);
        await service.SetStateAsync(session, "open", Audit(db));
        var tickets = new List<QueueEntry>();
        foreach (var id in ids) tickets.Add(await service.CheckInAsync(id, Audit(db)));
        var duplicate = await service.CheckInAsync(ids[0], Audit(db));
        Assert.Equal(tickets[0].TicketNumber, duplicate.TicketNumber);
        Assert.Equal(4, await db.QueueEntries.CountAsync());
        Assert.Equal(new[] { 1, 2, 3, 4 }, tickets.Select(x => x.TicketNumber));
        var called = await service.CallNextAsync(session, Audit(db, DoctorUserId, "Doctor"));
        Assert.Equal(1, called.TicketNumber);
        var nextCall = await service.CallNextAsync(session, Audit(db, DoctorUserId, "Doctor"));
        Assert.Equal(called.Id, nextCall.Id);
        await service.TransitionAsync(called.Id, "start", Audit(db, DoctorUserId, "Doctor"));
        await Assert.ThrowsAsync<ApiException>(() => service.CallNextAsync(session, Audit(db, DoctorUserId, "Doctor")));
        await service.TransitionAsync(called.Id, "complete", Audit(db, DoctorUserId, "Doctor"));
        await Assert.ThrowsAsync<ApiException>(() => service.TransitionAsync(called.Id, "complete", Audit(db, DoctorUserId, "Doctor")));
        Assert.Equal(Lookup.Completed, await db.Appointments.Where(x => x.AppointmentID == ids[0]).Select(x => x.BookingStatusID).SingleAsync());
        Assert.Equal(ClinicQueueStates.Completed, await db.QueueEntries.Where(x => x.Id == called.Id).Select(x => x.Status).SingleAsync());
        var next = await service.CallNextAsync(session, Audit(db, DoctorUserId, "Doctor"));
        Assert.Equal(2, next.TicketNumber);
        await service.TransitionAsync(next.Id, "skip", Audit(db));
        await service.TransitionAsync(next.Id, "return", Audit(db));
        Assert.Equal(2, (await db.QueueEntries.SingleAsync(x => x.Id == next.Id)).TicketNumber);
        await service.SetStateAsync(session, "pause", Audit(db));
        await Assert.ThrowsAsync<ApiException>(() => service.CallNextAsync(session, Audit(db, DoctorUserId, "Doctor")));
        await service.SetStateAsync(session, "resume", Audit(db));
        await Assert.ThrowsAsync<ApiException>(() => service.SetStateAsync(session, "close", Audit(db)));
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.QueueTicketIssued && x.EntityId == ids[0].ToString()));
    }

    [Fact]
    public async Task CheckInEligibility_RejectsPendingCancelledCompletedAndExpiredHoldButAcceptsDepositAndCash()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (session, _) = await TodaySession(db);
        var pending = await Appointment(db, session, PatientSelfId, 9 * 60, Lookup.Pending);
        var cancelled = await Appointment(db, session, PatientSonId, 10 * 60, Lookup.Cancelled);
        var completed = await Appointment(db, session, PatientSelfId, 11 * 60, Lookup.Completed);
        foreach (var id in new[] { pending, cancelled, completed })
            await Assert.ThrowsAsync<ApiException>(() => new QueueService(db, TimeProvider.System).CheckInAsync(id, Audit(db)));
        var cash = await Appointment(db, session, PatientSonId, 12 * 60, Lookup.Confirmed);
        var cashTicket = await new QueueService(db, TimeProvider.System).CheckInAsync(cash, Audit(db));
        Assert.Equal(ClinicQueueStates.Waiting, cashTicket.Status);
        Assert.Equal(Lookup.CheckedIn, await db.Appointments.Where(x => x.AppointmentID == cash).Select(x => x.BookingStatusID).SingleAsync());

        var deposit = await Appointment(db, session, PatientSelfId, 13 * 60, Lookup.Confirmed);
        db.Payments.Add(new Payment { AppointmentID = deposit, PaymentMethodID = Lookup.MethodOnline,
            PaymentStatusID = Lookup.PayPaid, Amount = 50, PaidAt = DateTime.UtcNow, Purpose = PaymentModels.BookingDeposit });
        await db.SaveChangesAsync();
        Assert.Equal(ClinicQueueStates.Waiting, (await new QueueService(db, TimeProvider.System).CheckInAsync(deposit, Audit(db))).Status);

        var held = await Appointment(db, session, PatientSonId, 14 * 60, Lookup.Confirmed);
        db.Payments.Add(new Payment { AppointmentID = held, PaymentMethodID = Lookup.MethodOnline,
            PaymentStatusID = Lookup.PayPending, Amount = 50, Purpose = PaymentModels.BookingDeposit });
        await db.SaveChangesAsync();
        var ex = await Assert.ThrowsAsync<ApiException>(() => new QueueService(db, TimeProvider.System).CheckInAsync(held, Audit(db)));
        Assert.Equal("payment_pending", ex.Message);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task EightParallelDuplicateCheckInsIssueOneStableTicket(int round)
    {
        using var file = new FileTestDb();
        int session, appointmentId;
        await using (var setup = file.NewContext())
        {
            (session, _) = await TodaySession(setup);
            appointmentId = await Appointment(setup, session, PatientSelfId, 9 * 60 + round * 30);
        }
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = new AppDbContext(file.Options);
            try { return (Entry: await new QueueService(db, TimeProvider.System).CheckInAsync(appointmentId, Audit(db)), Error: ""); }
            catch (Exception ex) { return (Entry: (QueueEntry?)null, Error: ex.GetType().Name); }
        })).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(tasks);
        Assert.DoesNotContain(results, x => x.Error != "");
        Assert.Single(results.Select(x => x.Entry!.TicketNumber).Distinct());
        await using var check = file.NewContext();
        Assert.Equal(1, await check.QueueEntries.CountAsync(x => x.AppointmentId == appointmentId));
        Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.Action == AuditActions.QueueTicketIssued));
    }

    [Fact]
    public async Task DoctorCannotCallAnotherDoctorsQueue_ReceptionistClinicScopeAndPatientProjection()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var appointment = await Appointment(db, session, PatientSelfId, 9 * 60);
        var entry = await new QueueService(db, TimeProvider.System).CheckInAsync(appointment, Audit(db));
        var controller = Appointments(db, PatientUserId, "Patient");
        Assert.NotNull(controller);
        var patientController = TestKit.As(new QueuesController(db, TimeProvider.System), PatientUserId, "Patient");
        var response = await Result(await patientController.Mine(appointment));
        Assert.Equal(200, response.Status);
        Assert.True(response.Body!.Value.TryGetProperty("ticketNumber", out _));
        Assert.False(response.Body.Value.TryGetProperty("patientName", out _));
        Assert.False(response.Body.Value.TryGetProperty("otherPatientId", out _));
        Assert.Equal(0, response.Body.Value.GetProperty("waitEstimate").GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal("none", response.Body.Value.GetProperty("waitEstimate").GetProperty("confidence").GetString());
        var wrongOwner = TestKit.As(new QueuesController(db, TimeProvider.System), AdminUserId + 99, "Patient");
        Assert.Equal(404, (await Result(await wrongOwner.Mine(appointment))).Status);
        var unrelatedDoctor = TestKit.As(new QueuesController(db, TimeProvider.System), DoctorUserId + 99, "Doctor");
        Assert.Equal(404, (await Result(await unrelatedDoctor.Get(session))).Status); // existence-hiding since Round 8
        Assert.Equal(ClinicQueueStates.Waiting, entry.Status);
    }

    [Fact]
    public async Task WaitEstimate_ControlledClockFallbackVersionPauseCalledCompletedAndClosedStates()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var now = new DateTimeOffset(DateTime.UtcNow);
        var clock = new FixedClock(now);
        var queue = new QueueService(db, clock);
        var first = await Appointment(db, session, PatientSelfId, 9 * 60);
        var second = await Appointment(db, session, PatientSonId, 10 * 60);
        var firstEntry = await queue.CheckInAsync(first, Audit(db));
        var secondEntry = await queue.CheckInAsync(second, Audit(db));
        var patient = TestKit.As(new QueuesController(db, clock, estimates: Estimates(db, clock)),
            PatientUserId, "Patient");

        var response = await Result(await patient.Mine(second));
        Assert.Equal(200, response.Status);
        var body = response.Body!.Value;
        var version = await QueueVersion(db, session);
        Assert.Equal(version, body.GetProperty("queueVersion").GetInt64());
        Assert.Equal(secondEntry.TicketNumber, body.GetProperty("ticketNumber").GetInt32());
        Assert.Equal("Open", body.GetProperty("queueStatus").GetString());
        Assert.Equal(1, body.GetProperty("patientsAhead").GetInt32());
        var estimate = body.GetProperty("waitEstimate");
        Assert.Equal("Open", estimate.GetProperty("queueStatus").GetString());
        Assert.Equal("Waiting", estimate.GetProperty("entryStatus").GetString());
        Assert.Equal(secondEntry.TicketNumber, estimate.GetProperty("ticketNumber").GetInt32());
        Assert.Equal(1, estimate.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(20, estimate.GetProperty("minWaitMinutes").GetInt32());
        Assert.Equal(20, estimate.GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal(20, estimate.GetProperty("maxWaitMinutes").GetInt32());
        Assert.Equal("none", estimate.GetProperty("confidence").GetString());
        Assert.Equal(now.UtcDateTime, estimate.GetProperty("generatedAtUtc").GetDateTime());
        Assert.Equal(version, estimate.GetProperty("queueVersion").GetInt64());
        Assert.Equal("Africa/Cairo", estimate.GetProperty("timezone").GetString());
        Assert.Equal(new[]
        {
            "appointmentId", "currentTicketNumber", "patientsAhead", "queueStatus", "queueVersion",
            "status", "ticketNumber", "updatedAtUtc", "waitEstimate"
        }, PropertyNames(body));
        Assert.Equal(new[]
        {
            "confidence", "entryStatus", "expectedWaitMinutes", "generatedAtUtc", "maxWaitMinutes",
            "minWaitMinutes", "patientsAhead", "queueStatus", "queueVersion", "ticketNumber", "timezone"
        }, PropertyNames(estimate));

        await queue.SetStateAsync(session, "pause", Audit(db));
        var pausedBody = (await Result(await patient.Mine(second))).Body!.Value;
        Assert.Equal("Paused", pausedBody.GetProperty("queueStatus").GetString());
        var paused = pausedBody.GetProperty("waitEstimate");
        Assert.Equal("Paused", paused.GetProperty("queueStatus").GetString());
        Assert.Equal(JsonValueKind.Null, paused.GetProperty("minWaitMinutes").ValueKind);
        Assert.Equal(JsonValueKind.Null, paused.GetProperty("expectedWaitMinutes").ValueKind);
        Assert.Equal(JsonValueKind.Null, paused.GetProperty("maxWaitMinutes").ValueKind);
        Assert.Equal(await QueueVersion(db, session), paused.GetProperty("queueVersion").GetInt64());

        await queue.SetStateAsync(session, "resume", Audit(db));
        var resumed = (await Result(await patient.Mine(second))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal(20, resumed.GetProperty("expectedWaitMinutes").GetInt32());

        var called = await queue.CallNextAsync(session, Audit(db, DoctorUserId, "Doctor"));
        Assert.Equal(firstEntry.Id, called.Id);
        var waitingEstimate = (await Result(await patient.Mine(second))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal("Waiting", waitingEstimate.GetProperty("entryStatus").GetString());
        Assert.Equal(1, waitingEstimate.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(20, waitingEstimate.GetProperty("expectedWaitMinutes").GetInt32());
        var calledBody = (await Result(await patient.Mine(first))).Body!.Value;
        Assert.Equal("Called", calledBody.GetProperty("status").GetString());
        var calledEstimate = calledBody.GetProperty("waitEstimate");
        Assert.Equal("Called", calledEstimate.GetProperty("entryStatus").GetString());
        Assert.Equal(0, calledEstimate.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(JsonValueKind.Null, calledEstimate.GetProperty("expectedWaitMinutes").ValueKind);
        Assert.Equal(JsonValueKind.Null, calledEstimate.GetProperty("maxWaitMinutes").ValueKind);

        await queue.TransitionAsync(called.Id, "start", Audit(db, DoctorUserId, "Doctor"));
        await queue.TransitionAsync(called.Id, "complete", Audit(db, DoctorUserId, "Doctor"));
        var completedBody = (await Result(await patient.Mine(first))).Body!.Value;
        Assert.Equal("Open", completedBody.GetProperty("queueStatus").GetString());
        var completedEstimate = completedBody.GetProperty("waitEstimate");
        Assert.Equal("Completed", completedEstimate.GetProperty("entryStatus").GetString());
        Assert.Equal(JsonValueKind.Null, completedEstimate.GetProperty("expectedWaitMinutes").ValueKind);
        Assert.Equal(JsonValueKind.Null, completedEstimate.GetProperty("maxWaitMinutes").ValueKind);

        await queue.TransitionAsync(secondEntry.Id, "no-show", Audit(db));
        await queue.SetStateAsync(session, "close", Audit(db));
        var closed = (await Result(await patient.Mine(first))).Body!.Value;
        Assert.Equal("Closed", closed.GetProperty("queueStatus").GetString());
        Assert.Equal(JsonValueKind.Null, closed.GetProperty("waitEstimate").GetProperty("expectedWaitMinutes").ValueKind);
        var noShow = (await Result(await patient.Mine(second))).Body!.Value;
        Assert.Equal("Closed", noShow.GetProperty("queueStatus").GetString());
        Assert.Equal("NoShow", noShow.GetProperty("waitEstimate").GetProperty("entryStatus").GetString());
        Assert.Equal(JsonValueKind.Null, noShow.GetProperty("waitEstimate").GetProperty("expectedWaitMinutes").ValueKind);
    }

    [Fact]
    public async Task WaitEstimate_LowSampleFallbackIgnoresImplausibleConsultationDurations()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var now = new DateTimeOffset(DateTime.UtcNow);
        var clock = new FixedClock(now);
        var queue = new QueueService(db, clock);
        var sessionQueue = await queue.GetOrCreateAsync(session);
        await AddCompletedHistory(db, session, sessionQueue.Id, now.UtcDateTime,
            (9, 1), (10, 1), (11, 1), (12, 1), (13, 1), (14, 1), (15, 1),
            (4, 1), (121, 1), (150, 1));
        sessionQueue.NextTicketNumber = 11;
        await db.SaveChangesAsync();
        await queue.SetStateAsync(session, "open", Audit(db));
        var first = await Appointment(db, session, PatientSelfId, 9 * 60);
        var second = await Appointment(db, session, PatientSonId, 10 * 60);
        await queue.CheckInAsync(first, Audit(db));
        await queue.CheckInAsync(second, Audit(db));

        var patient = TestKit.As(new QueuesController(db, clock, estimates: Estimates(db, clock)),
            PatientUserId, "Patient");
        var estimate = (await Result(await patient.Mine(second))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal(1, estimate.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(20, estimate.GetProperty("minWaitMinutes").GetInt32());
        Assert.Equal(20, estimate.GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal(20, estimate.GetProperty("maxWaitMinutes").GetInt32());
        Assert.Equal("low", estimate.GetProperty("confidence").GetString());
    }

    [Fact]
    public async Task WaitEstimate_CapsAtConfiguredMaximumBound()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var clock = new FixedClock(new DateTimeOffset(DateTime.UtcNow));
        var queue = new QueueService(db, clock);
        var ids = new List<int>();
        for (var i = 0; i < 3; i++)
            ids.Add(await Appointment(db, session, i % 2 == 0 ? PatientSelfId : PatientSonId, (9 + i) * 60));
        foreach (var id in ids) await queue.CheckInAsync(id, Audit(db));

        var patient = TestKit.As(new QueuesController(db, clock,
            estimates: Estimates(db, clock, new QueueWaitEstimateOptions { MaxEstimateMinutes = 35 })),
            PatientUserId, "Patient");
        var secondEstimate = (await Result(await patient.Mine(ids[1]))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal(20, secondEstimate.GetProperty("expectedWaitMinutes").GetInt32());
        var thirdEstimate = (await Result(await patient.Mine(ids[2]))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal(2, thirdEstimate.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(35, thirdEstimate.GetProperty("minWaitMinutes").GetInt32());
        Assert.Equal(35, thirdEstimate.GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal(35, thirdEstimate.GetProperty("maxWaitMinutes").GetInt32());
        Assert.Equal("none", thirdEstimate.GetProperty("confidence").GetString());
    }

    [Fact]
    public async Task WaitEstimate_UsesValidCompletedHistoryPercentilesAndAppointmentAwareOrder()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var now = new DateTimeOffset(DateTime.UtcNow);
        var clock = new FixedClock(now);
        var queueService = new QueueService(db, clock);
        var queue = await queueService.GetOrCreateAsync(session);
        await AddCompletedHistory(db, session, queue.Id, now.UtcDateTime,
            (10, 1), (12, 1), (14, 1), (16, 1), (18, 1), (20, 1), (22, 1), (24, 1),
            (4, 1), (121, 1), (150, 1), (100, 91));
        queue.NextTicketNumber = 13;
        await db.SaveChangesAsync();
        await queueService.SetStateAsync(session, "open", Audit(db));
        var earlier = await Appointment(db, session, PatientSelfId, 9 * 60);
        var later = await Appointment(db, session, PatientSonId, 10 * 60);
        var laterEntry = await queueService.CheckInAsync(later, Audit(db));
        var earlierEntry = await queueService.CheckInAsync(earlier, Audit(db));
        Assert.Equal(13, laterEntry.TicketNumber);
        Assert.Equal(14, earlierEntry.TicketNumber);

        var patient = TestKit.As(new QueuesController(db, clock, estimates: Estimates(db, clock)),
            PatientUserId, "Patient");
        var laterBody = (await Result(await patient.Mine(later))).Body!.Value;
        var laterEstimate = laterBody.GetProperty("waitEstimate");
        Assert.Equal(1, laterBody.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(1, laterEstimate.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(12, laterEstimate.GetProperty("minWaitMinutes").GetInt32());
        Assert.Equal(17, laterEstimate.GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal(22, laterEstimate.GetProperty("maxWaitMinutes").GetInt32());
        Assert.Equal("medium", laterEstimate.GetProperty("confidence").GetString()); // high needs >=50 samples since Round 8 (B-49)
        Assert.Equal(await QueueVersion(db, session), laterEstimate.GetProperty("queueVersion").GetInt64());
        Assert.Equal(now.UtcDateTime, laterEstimate.GetProperty("generatedAtUtc").GetDateTime());

        var earlierEstimate = (await Result(await patient.Mine(earlier))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal(0, earlierEstimate.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(0, earlierEstimate.GetProperty("minWaitMinutes").GetInt32());
        Assert.Equal(0, earlierEstimate.GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal(0, earlierEstimate.GetProperty("maxWaitMinutes").GetInt32());
    }

    [Fact]
    public async Task WaitEstimate_CountsCalledAndServingPatientOnceAndUsesRemainingWork()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var now = new DateTimeOffset(DateTime.UtcNow);
        var clock = new FixedClock(now);
        var queueService = new QueueService(db, clock);
        var queue = await queueService.GetOrCreateAsync(session);
        await AddCompletedHistory(db, session, queue.Id, now.UtcDateTime,
            (10, 1), (12, 1), (14, 1), (16, 1), (18, 1), (20, 1), (22, 1), (24, 1));
        queue.NextTicketNumber = 9;
        await db.SaveChangesAsync();
        await queueService.SetStateAsync(session, "open", Audit(db));
        var currentId = await Appointment(db, session, PatientSelfId, 9 * 60);
        var waitingId = await Appointment(db, session, PatientSonId, 10 * 60);
        await queueService.CheckInAsync(currentId, Audit(db));
        await queueService.CheckInAsync(waitingId, Audit(db));
        var called = await queueService.CallNextAsync(session, Audit(db, DoctorUserId, "Doctor"));

        var patientAtStart = TestKit.As(new QueuesController(db, clock, estimates: Estimates(db, clock)),
            PatientUserId, "Patient");
        var calledWaiting = (await Result(await patientAtStart.Mine(waitingId))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal(1, calledWaiting.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(12, calledWaiting.GetProperty("minWaitMinutes").GetInt32());
        Assert.Equal(17, calledWaiting.GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal(22, calledWaiting.GetProperty("maxWaitMinutes").GetInt32());
        var calledOwn = (await Result(await patientAtStart.Mine(currentId))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal("Called", calledOwn.GetProperty("entryStatus").GetString());
        Assert.Equal(JsonValueKind.Null, calledOwn.GetProperty("expectedWaitMinutes").ValueKind);

        await queueService.TransitionAsync(called.Id, "start", Audit(db, DoctorUserId, "Doctor"));
        var plusFive = new FixedClock(now.AddMinutes(5));
        var patientAtFive = TestKit.As(new QueuesController(db, plusFive, estimates: Estimates(db, plusFive)),
            PatientUserId, "Patient");
        var servingWaiting = (await Result(await patientAtFive.Mine(waitingId))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal("Waiting", servingWaiting.GetProperty("entryStatus").GetString());
        Assert.Equal(1, servingWaiting.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(7, servingWaiting.GetProperty("minWaitMinutes").GetInt32());
        Assert.Equal(12, servingWaiting.GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal(17, servingWaiting.GetProperty("maxWaitMinutes").GetInt32());
        Assert.Equal(now.AddMinutes(5).UtcDateTime, servingWaiting.GetProperty("generatedAtUtc").GetDateTime());
        var servingOwn = (await Result(await patientAtFive.Mine(currentId))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal("InConsultation", servingOwn.GetProperty("entryStatus").GetString());
        Assert.Equal(0, servingOwn.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(JsonValueKind.Null, servingOwn.GetProperty("expectedWaitMinutes").ValueKind);

        var plusThirty = new FixedClock(now.AddMinutes(30));
        var patientAtThirty = TestKit.As(new QueuesController(db, plusThirty, estimates: Estimates(db, plusThirty)),
            PatientUserId, "Patient");
        var overdue = (await Result(await patientAtThirty.Mine(waitingId))).Body!.Value.GetProperty("waitEstimate");
        Assert.Equal(1, overdue.GetProperty("patientsAhead").GetInt32());
        Assert.Equal(0, overdue.GetProperty("minWaitMinutes").GetInt32());
        Assert.Equal(0, overdue.GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal(0, overdue.GetProperty("maxWaitMinutes").GetInt32());
    }

    [Fact]
    public async Task WaitEstimate_StaffSnapshotAddsEstimateAndPatientNameWithoutPhoneOrFinancialFields()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var clock = new FixedClock(new DateTimeOffset(DateTime.UtcNow));
        var queue = new QueueService(db, clock);
        var first = await Appointment(db, session, PatientSelfId, 9 * 60);
        var second = await Appointment(db, session, PatientSonId, 10 * 60);
        await queue.CheckInAsync(first, Audit(db));
        await queue.CheckInAsync(second, Audit(db));
        var staff = TestKit.As(new QueuesController(db, clock, estimates: Estimates(db, clock)),
            ReceptionUserId, "Receptionist");
        var response = await Result(await staff.Get(session));
        Assert.Equal(200, response.Status);
        var body = response.Body!.Value;
        Assert.Equal(new[]
        {
            "currentTicketNumber", "doctorSessionId", "entries", "generatedAtUtc", "id",
            "nextTicketNumber", "queueVersion", "status", "version"
        }, PropertyNames(body));
        var entries = body.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);
        foreach (var entry in entries)
        {
            // Staff snapshot contract: patientName is shown to clinic staff; phone and
            // financial fields stay out (the TV display snapshot remains nameless).
            Assert.Equal(new[]
            {
                "appointmentId", "id", "joinedAtUtc", "patientName", "status", "ticketNumber", "waitEstimate"
            }, PropertyNames(entry));
        }
        Assert.Equal(1, entries[0].GetProperty("ticketNumber").GetInt32());
        Assert.Equal(0, entries[0].GetProperty("waitEstimate").GetProperty("expectedWaitMinutes").GetInt32());
        Assert.Equal(2, entries[1].GetProperty("ticketNumber").GetInt32());
        Assert.Equal(20, entries[1].GetProperty("waitEstimate").GetProperty("expectedWaitMinutes").GetInt32());
    }

    [Fact]
    public async Task AppointmentAwareOrderBeatsTicketNumberForCallNextAndPatientsAhead()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var earlierAppointment = await Appointment(db, session, PatientSelfId, 9 * 60);
        var laterAppointment = await Appointment(db, session, PatientSonId, 10 * 60);
        var service = new QueueService(db, TimeProvider.System);
        var laterTicket = await service.CheckInAsync(laterAppointment, Audit(db));
        var earlierTicket = await service.CheckInAsync(earlierAppointment, Audit(db));
        Assert.Equal(1, laterTicket.TicketNumber);
        Assert.Equal(2, earlierTicket.TicketNumber);
        var snapshot = await Result(await TestKit.As(new QueuesController(db, TimeProvider.System),
            PatientUserId, "Patient").Mine(laterAppointment));
        Assert.Equal(200, snapshot.Status);
        Assert.Equal(1, snapshot.Body!.Value.GetProperty("patientsAhead").GetInt32());
        await service.SetStateAsync(session, "open", Audit(db));
        var called = await service.CallNextAsync(session, Audit(db, DoctorUserId, "Doctor"));
        Assert.Equal(earlierTicket.Id, called.Id);
    }

    [Fact]
    public async Task ExistingDoctorAppointmentActionsUseQueueAndCannotStartOutOfOrder()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var (session, _) = await TodaySession(db);
        var earlier = await Appointment(db, session, PatientSelfId, 9 * 60);
        var later = await Appointment(db, session, PatientSonId, 10 * 60);
        var service = new QueueService(db, TimeProvider.System);
        var laterEntry = await service.CheckInAsync(later, Audit(db));
        var earlierEntry = await service.CheckInAsync(earlier, Audit(db));
        var doctorUserId = await db.Doctors.Where(x => x.DoctorID == Doctor1).Select(x => x.UserID).SingleAsync();
        var doctor = Appointments(db, doctorUserId, "Doctor");

        var nonNextResult = await Result(await doctor.ChangeStatus(later, new StatusDto { Status = "InConsultation" }));
        Assert.True(nonNextResult.Status == 409, $"Unexpected status {nonNextResult.Status}: {nonNextResult.Body}");
        Assert.Equal(ClinicQueueStates.Waiting, await db.QueueEntries.Where(x => x.Id == laterEntry.Id).Select(x => x.Status).SingleAsync());
        Assert.Equal(200, (await Result(await doctor.ChangeStatus(earlier, new StatusDto { Status = "InConsultation" }))).Status);
        Assert.Equal(Lookup.InConsultation, await db.Appointments.Where(x => x.AppointmentID == earlier)
            .Select(x => x.BookingStatusID).SingleAsync());
        Assert.Equal(ClinicQueueStates.InConsultation, await db.QueueEntries.Where(x => x.Id == earlierEntry.Id)
            .Select(x => x.Status).SingleAsync());
        Assert.Equal(200, (await Result(await doctor.ChangeStatus(earlier, new StatusDto { Status = "Completed" }))).Status);
        Assert.Equal(Lookup.Completed, await db.Appointments.Where(x => x.AppointmentID == earlier)
            .Select(x => x.BookingStatusID).SingleAsync());
    }

    [Fact]
    public async Task QueuePauseCloseRestartAndNoTicketReuse()
    {
        using var file = new FileTestDb();
        int session, firstId;
        await using (var db = file.NewContext())
        {
            (session, _) = await TodaySession(db);
            firstId = await Appointment(db, session, PatientSelfId, 9 * 60);
            var service = new QueueService(db, TimeProvider.System);
            var first = await service.CheckInAsync(firstId, Audit(db));
            await service.TransitionAsync(first.Id, "no-show", Audit(db));
            var secondId = await Appointment(db, session, PatientSonId, 10 * 60);
            var second = await service.CheckInAsync(secondId, Audit(db));
            Assert.Equal(first.TicketNumber + 1, second.TicketNumber);
            await service.SetStateAsync(session, "pause", Audit(db));
        }
        await using (var restarted = file.NewContext())
        {
            var queue = await restarted.SessionQueues.SingleAsync(x => x.DoctorSessionId == session);
            Assert.Equal(ClinicQueueStates.Paused, queue.Status);
            Assert.Equal(3, queue.NextTicketNumber);
            await new QueueService(restarted, TimeProvider.System).SetStateAsync(session, "resume", Audit(restarted));
        }
    }

    [Fact]
    public async Task ControlledClockPersistsLifecycleTimes_AndAuditFailureRollsBackCheckInAtomically()
    {
        using var file = new FileTestDb();
        int session, appointmentId;
        var instant = new DateTimeOffset(2026, 12, 21, 12, 34, 56, TimeSpan.Zero);
        await using (var db = file.NewContext())
        {
            (session, _) = await TodaySession(db);
            appointmentId = await Appointment(db, session, PatientSelfId, 9 * 60);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER InjectQueueAuditFailure BEFORE INSERT ON AuditLogs
                WHEN NEW.Action = 'queue.ticket_issued'
                BEGIN SELECT RAISE(ABORT, 'injected queue audit failure'); END;
                """);
            // Audit trigger abort is a constraint failure, not a concurrency conflict:
            // it surfaces as DbUpdateException and the whole check-in rolls back.
            await Assert.ThrowsAsync<DbUpdateException>(() =>
                new QueueService(db, new FixedClock(instant)).CheckInAsync(appointmentId, Audit(db)));
            Assert.Equal(Lookup.Confirmed, await db.Appointments.Where(x => x.AppointmentID == appointmentId)
                .Select(x => x.BookingStatusID).SingleAsync());
            Assert.Equal(0, await db.QueueEntries.CountAsync());
            Assert.Equal(0, await db.SessionQueues.CountAsync());
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER InjectQueueAuditFailure;");
        }
        await using (var db = file.NewContext())
        {
            var queueService = new QueueService(db, new FixedClock(instant));
            var entry = await queueService.CheckInAsync(appointmentId, Audit(db));
            Assert.Equal(instant.UtcDateTime, entry.JoinedAtUtc);
            await queueService.TransitionAsync(entry.Id, "no-show", Audit(db));
            Assert.Equal(instant.UtcDateTime, (await db.QueueEntries.SingleAsync(x => x.Id == entry.Id)).JoinedAtUtc);
            Assert.Equal(Lookup.NoShow, await db.Appointments.Where(x => x.AppointmentID == appointmentId)
                .Select(x => x.BookingStatusID).SingleAsync());
        }
    }
}
