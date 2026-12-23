using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>
/// Round 6B evidence on real Kestrel + real SQLite migrations: hub authentication,
/// role/clinic/ownership scoping, post-commit versioned broadcasts, privacy-safe payloads,
/// reconnect snapshot reconciliation and transport failure isolation.
/// </summary>
public sealed class Round6BQueueRealtimeTests
{
    private static readonly string[] PatientPayloadKeys =
    {
        "appointmentId", "ticketNumber", "status", "queueStatus", "queueVersion",
        "currentTicketNumber", "patientsAhead", "updatedAtUtc"
    };

    private static async Task<(int SessionId, int AppointmentId)> SeedConfirmedTodayAsync(NotificationTestHost host,
        int patientId = PatientSelfId, int timeOffsetMinutes = 0)
    {
        var sessionId = 0;
        var appointmentId = 0;
        await host.DbAsync(async db =>
        {
            var session = await db.DoctorSessions.Include(x => x.DoctorClinic)
                .Where(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1 &&
                    x.SessionDate == CairoTime.Today && x.IsActive)
                .OrderBy(x => x.StartTime).FirstAsync();
            sessionId = session.SessionID;
            var appointment = new Appointment
            {
                DoctorID = session.DoctorID, ClinicID = session.ClinicID, PatientID = patientId,
                BookedByUserID = PatientUserId, BookingStatusID = Lookup.Confirmed,
                AppointmentDate = session.SessionDate,
                AppointmentTime = new TimeOnly(9, 0).AddMinutes(timeOffsetMinutes),
                DurationMinutes = session.DoctorClinic.ConsultationDurationMinutes,
                ConsultationPrice = session.DoctorClinic.ConsultationPrice,
                QueueNumber = 800 + timeOffsetMinutes, SessionID = sessionId
            };
            db.Appointments.Add(appointment);
            await db.SaveChangesAsync();
            appointmentId = appointment.AppointmentID;
        });
        return (sessionId, appointmentId);
    }

    private static async Task AddClinic2ReceptionistAsync(NotificationTestHost host, string email, string password)
    {
        await host.DbAsync(async db =>
        {
            var hasher = new PasswordHasher<User>();
            var user = new User { FullName = "Clinic Two Reception", Email = email, Phone = "01099990002" };
            user.PasswordHash = hasher.HashPassword(user, password);
            user.UserRoles.Add(new UserRole { RoleID = Lookup.RoleReceptionist });
            var receptionist = new Receptionist { User = user };
            receptionist.ClinicReceptionists.Add(new ClinicReceptionist { ClinicID = 2 });
            db.Receptionists.Add(receptionist);
            await db.SaveChangesAsync();
        });
    }

    private static async Task<string> LoginAsync(NotificationTestHost host, string email, string password)
    {
        using var response = await host.Client.PostAsJsonAsync("/api/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("token").GetString()!;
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

    private static async Task<JsonElement> InvokeAsync(NotificationTestHost host, HttpMethod method, string url,
        string token, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{method} {url} -> {(int)response.StatusCode}: {text}");
        return string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> NextAsync(ChannelReader<JsonElement> reader, int timeoutMs = 10000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        return await reader.ReadAsync(cts.Token);
    }

    private static async Task<JsonElement> NextVersionAsync(ChannelReader<JsonElement> reader, int version,
        int timeoutMs = 10000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (true)
        {
            var update = await reader.ReadAsync(cts.Token);
            if (update.GetProperty("queueVersion").GetInt32() >= version) return update;
            // A queued pre-reconnect broadcast can arrive after the authoritative reconnect
            // snapshot. Clients already discard these duplicate/stale versions.
        }
    }

    private static async Task StopSafeAsync(HubConnection connection)
    {
        try { if (connection.State != HubConnectionState.Disconnected) await connection.StopAsync(); }
        catch { /* best-effort cleanup */ }
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ActualKestrel_StaffAndPatientUpdatesAreAuthorizedVersionedAndPrivate()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false);
        var (sessionId, appointment1) = await SeedConfirmedTodayAsync(host, PatientSelfId, 0);
        var (_, appointment2) = await SeedConfirmedTodayAsync(host, PatientSonId, 60);
        var patientToken = await host.LoginAsync("patient@ehgezly.local");
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");

        var staffUpdates = Channel.CreateUnbounded<JsonElement>();
        var patientUpdates = Channel.CreateUnbounded<JsonElement>();
        var staff = BuildHub(host, receptionToken);
        var patient = BuildHub(host, patientToken);
        staff.On<JsonElement>(QueueRealtimeEvents.StaffUpdated, p => staffUpdates.Writer.TryWrite(p.Clone()));
        patient.On<JsonElement>(QueueRealtimeEvents.PatientUpdated, p => patientUpdates.Writer.TryWrite(p.Clone()));
        try
        {
            await staff.StartAsync();
            var staffSnapshot = await staff.InvokeAsync<JsonElement>("SubscribeSession", sessionId);
            Assert.Equal(sessionId, staffSnapshot.GetProperty("sessionId").GetInt32());
            var initialVersion = staffSnapshot.GetProperty("queueVersion").GetInt32();

            await patient.StartAsync();
            var patientInitial = await patient.InvokeAsync<JsonElement>("SubscribeAppointment", appointment1);
            Assert.Equal(appointment1, patientInitial.GetProperty("appointmentId").GetInt32());
            Assert.False(patientInitial.GetProperty("checkedIn").GetBoolean());
            Assert.Equal("NotCheckedIn", patientInitial.GetProperty("status").GetString());

            // 1) Check-in is committed first, then broadcast to staff and the owning patient group.
            var checkedIn = await InvokeAsync(host, HttpMethod.Post, $"/api/appointments/{appointment1}/status",
                receptionToken, new { status = "CheckedIn" });
            Assert.Equal(1, checkedIn.GetProperty("ticketNumber").GetInt32());

            var staffV1 = await NextAsync(staffUpdates.Reader);
            Assert.Equal(sessionId, staffV1.GetProperty("sessionId").GetInt32());
            Assert.Equal(initialVersion + 1, staffV1.GetProperty("queueVersion").GetInt32());
            Assert.Equal("Open", staffV1.GetProperty("status").GetString());
            Assert.Equal(1, staffV1.GetProperty("waitingCount").GetInt32());
            Assert.Equal(1, staffV1.GetProperty("entries").GetArrayLength());
            var staffEntry = staffV1.GetProperty("entries")[0];
            Assert.Equal(1, staffEntry.GetProperty("ticketNumber").GetInt32());
            Assert.Equal("Waiting", staffEntry.GetProperty("status").GetString());
            var staffRaw = staffV1.GetRawText();
            foreach (var forbidden in new[] { "patientName", "fullName", "phone", "email", "visitReason", "notes", "payments" })
                Assert.DoesNotContain(forbidden, staffRaw);
            Assert.DoesNotContain("عمر", staffRaw);
            Assert.DoesNotContain("01000000002", staffRaw);

            var patientV1 = await NextAsync(patientUpdates.Reader);
            Assert.Equal(appointment1, patientV1.GetProperty("appointmentId").GetInt32());
            Assert.Equal(1, patientV1.GetProperty("ticketNumber").GetInt32());
            Assert.Equal("Waiting", patientV1.GetProperty("status").GetString());
            Assert.Equal("Open", patientV1.GetProperty("queueStatus").GetString());
            Assert.Equal(staffV1.GetProperty("queueVersion").GetInt32(), patientV1.GetProperty("queueVersion").GetInt32());
            Assert.Equal(0, patientV1.GetProperty("patientsAhead").GetInt32());
            Assert.Equal(PatientPayloadKeys.OrderBy(x => x), patientV1.EnumerateObject().Select(x => x.Name).OrderBy(x => x));
            var patientRaw = patientV1.GetRawText();
            Assert.DoesNotContain("عمر", patientRaw);
            Assert.DoesNotContain("01000000002", patientRaw);
            Assert.DoesNotContain("\"entries\"", patientRaw);

            // 2) A second patient's check-in updates the staff list but never leaks that
            //    appointment into the first patient's payload.
            await InvokeAsync(host, HttpMethod.Post, $"/api/appointments/{appointment2}/status",
                receptionToken, new { status = "CheckedIn" });
            var staffV2 = await NextAsync(staffUpdates.Reader);
            Assert.Equal(2, staffV2.GetProperty("waitingCount").GetInt32());
            Assert.Equal(2, staffV2.GetProperty("queueVersion").GetInt32());
            var patientV2 = await NextAsync(patientUpdates.Reader);
            Assert.Equal(appointment1, patientV2.GetProperty("appointmentId").GetInt32());
            Assert.Equal(2, patientV2.GetProperty("queueVersion").GetInt32());
            Assert.DoesNotContain($"\"appointmentId\":{appointment2}", patientV2.GetRawText());
            Assert.Equal(PatientPayloadKeys.OrderBy(x => x), patientV2.EnumerateObject().Select(x => x.Name).OrderBy(x => x));

            // 3) Call-next, start and complete arrive in order with strictly increasing versions.
            var called = await InvokeAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/call-next", doctorToken);
            var entryId = called.GetProperty("id").GetInt32();
            Assert.Equal(appointment1, called.GetProperty("appointmentId").GetInt32());
            var staffV3 = await NextAsync(staffUpdates.Reader);
            Assert.Equal(3, staffV3.GetProperty("queueVersion").GetInt32());
            Assert.Equal(1, staffV3.GetProperty("currentTicketNumber").GetInt32());
            var patientV3 = await NextAsync(patientUpdates.Reader);
            Assert.Equal(3, patientV3.GetProperty("queueVersion").GetInt32());
            Assert.Equal("Called", patientV3.GetProperty("status").GetString());
            Assert.Equal(1, patientV3.GetProperty("currentTicketNumber").GetInt32());

            await InvokeAsync(host, HttpMethod.Post, $"/api/queues/entries/{entryId}/start", doctorToken);
            var staffV4 = await NextAsync(staffUpdates.Reader);
            var patientV4 = await NextAsync(patientUpdates.Reader);
            Assert.Equal(4, staffV4.GetProperty("queueVersion").GetInt32());
            Assert.Equal(4, patientV4.GetProperty("queueVersion").GetInt32());
            Assert.Equal("InConsultation", patientV4.GetProperty("status").GetString());

            await InvokeAsync(host, HttpMethod.Post, $"/api/queues/entries/{entryId}/complete", doctorToken);
            var staffV5 = await NextAsync(staffUpdates.Reader);
            var patientV5 = await NextAsync(patientUpdates.Reader);
            Assert.Equal(5, staffV5.GetProperty("queueVersion").GetInt32());
            Assert.Equal(5, patientV5.GetProperty("queueVersion").GetInt32());
            Assert.Equal("Completed", patientV5.GetProperty("status").GetString());

            // 4) Version sequence is strictly monotonic and matches the committed DB version.
            var staffVersions = new[] { staffV1, staffV2, staffV3, staffV4, staffV5 }
                .Select(x => x.GetProperty("queueVersion").GetInt32()).ToArray();
            Assert.Equal(staffVersions.OrderBy(x => x), staffVersions);
            Assert.Equal(staffVersions.Length, staffVersions.Distinct().Count());
            await host.DbAsync(async db =>
            {
                var queue = await db.SessionQueues.AsNoTracking().SingleAsync(x => x.DoctorSessionId == sessionId);
                Assert.Equal(5, queue.Version);
                Assert.Equal(Lookup.Completed,
                    (await db.Appointments.AsNoTracking().SingleAsync(x => x.AppointmentID == appointment1)).BookingStatusID);
            });
        }
        finally
        {
            await StopSafeAsync(patient);
            await StopSafeAsync(staff);
        }
    }

    [Fact]
    public async Task ActualKestrel_SubscriptionsEnforceRoleClinicOwnershipAndActiveAccount()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false);
        var (sessionId, appointmentId) = await SeedConfirmedTodayAsync(host);
        await AddClinic2ReceptionistAsync(host, "clinic2-hub@example.test", "Synthetic!12345");
        var patientToken = await host.LoginAsync("patient@ehgezly.local");
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");
        var otherDoctorToken = await host.LoginAsync("mona.ibrahim@ehgezly.local");
        var clinic2Token = await LoginAsync(host, "clinic2-hub@example.test", "Synthetic!12345");
        var adminToken = await host.LoginAsync("admin@ehgezly.local");
        var outsiderToken = "";
        using (var register = await host.Client.PostAsJsonAsync("/api/auth/register", new
        {
            fullName = "Hub Outsider", email = "hub-outsider@example.test", phone = "01099887744", password = "Synthetic!12345"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, register.StatusCode);
            outsiderToken = (await register.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        }

        // Unauthenticated connection is rejected.
        var anonymous = BuildHub(host, null);
        await Assert.ThrowsAnyAsync<Exception>(() => anonymous.StartAsync());
        await anonymous.DisposeAsync();

        var connections = new List<HubConnection>();
        HubConnection Connect(string token)
        {
            var c = BuildHub(host, token);
            connections.Add(c);
            return c;
        }
        try
        {
            // Patient cannot subscribe to staff session groups or another patient's appointment.
            var patient = Connect(patientToken);
            await patient.StartAsync();
            var deniedSession = await Assert.ThrowsAsync<HubException>(() =>
                patient.InvokeAsync<JsonElement>("SubscribeSession", sessionId));
            Assert.Contains("queue_subscription_forbidden", deniedSession.Message);
            var own = await patient.InvokeAsync<JsonElement>("SubscribeAppointment", appointmentId);
            Assert.Equal(appointmentId, own.GetProperty("appointmentId").GetInt32());

            var outsider = Connect(outsiderToken);
            await outsider.StartAsync();
            var deniedAppointment = await Assert.ThrowsAsync<HubException>(() =>
                outsider.InvokeAsync<JsonElement>("SubscribeAppointment", appointmentId));
            Assert.Contains("queue_subscription_forbidden", deniedAppointment.Message);

            // Staff cannot subscribe to patient groups.
            var doctor = Connect(doctorToken);
            await doctor.StartAsync();
            var staffDeniedPatient = await Assert.ThrowsAsync<HubException>(() =>
                doctor.InvokeAsync<JsonElement>("SubscribeAppointment", appointmentId));
            Assert.Contains("queue_subscription_forbidden", staffDeniedPatient.Message);
            // Authorized doctor can subscribe to their own session.
            var doctorSnapshot = await doctor.InvokeAsync<JsonElement>("SubscribeSession", sessionId);
            Assert.Equal(sessionId, doctorSnapshot.GetProperty("sessionId").GetInt32());

            // Another doctor at the same clinic is forbidden.
            var otherDoctor = Connect(otherDoctorToken);
            await otherDoctor.StartAsync();
            var deniedDoctor = await Assert.ThrowsAsync<HubException>(() =>
                otherDoctor.InvokeAsync<JsonElement>("SubscribeSession", sessionId));
            Assert.Contains("queue_subscription_forbidden", deniedDoctor.Message);

            // Assigned receptionist and PlatformAdmin are allowed; clinic-2 receptionist is not.
            var reception = Connect(receptionToken);
            await reception.StartAsync();
            Assert.Equal(sessionId, (await reception.InvokeAsync<JsonElement>("SubscribeSession", sessionId))
                .GetProperty("sessionId").GetInt32());
            var clinic2 = Connect(clinic2Token);
            await clinic2.StartAsync();
            var deniedClinic = await Assert.ThrowsAsync<HubException>(() =>
                clinic2.InvokeAsync<JsonElement>("SubscribeSession", sessionId));
            Assert.Contains("queue_subscription_forbidden", deniedClinic.Message);
            var admin = Connect(adminToken);
            await admin.StartAsync();
            Assert.Equal(sessionId, (await admin.InvokeAsync<JsonElement>("SubscribeSession", sessionId))
                .GetProperty("sessionId").GetInt32());

            // A user deactivated after connecting is rejected by hub-level revalidation.
            await host.DbAsync(async db =>
            {
                var user = await db.Users.SingleAsync(x => x.Email == "clinic2-hub@example.test");
                user.IsActive = false;
                await db.SaveChangesAsync();
            });
            Exception? deactivatedError = null;
            try
            {
                await clinic2.InvokeAsync<JsonElement>("SubscribeSession", sessionId);
            }
            catch (Exception ex) { deactivatedError = ex; }
            Assert.NotNull(deactivatedError);
            if (deactivatedError is HubException hubEx)
                Assert.Contains("account_inactive", hubEx.Message);
            var closed = DateTime.UtcNow.AddSeconds(5);
            while (clinic2.State != HubConnectionState.Disconnected && DateTime.UtcNow < closed)
                await Task.Delay(25);
            Assert.Equal(HubConnectionState.Disconnected, clinic2.State);
        }
        finally
        {
            foreach (var c in connections) await StopSafeAsync(c);
        }
    }

    private sealed class DelegatePublisher(Action<int> onPublish) : IQueueUpdatePublisher
    {
        public void Publish(int sessionId) => onPublish(sessionId);
    }

    private sealed class ThrowingPublisher : IQueueUpdatePublisher
    {
        public void Publish(int sessionId) => throw new InvalidOperationException("transport unavailable");
    }

    [Fact]
    public async Task Service_PublishesOnlyAfterCommit_AndIsolatesPublisherFailures()
    {
        using var file = new FileTestDb();
        int sessionId, appointmentId, secondAppointmentId;
        await using (var setup = file.NewContext())
        {
            var session = await setup.DoctorSessions.Include(x => x.DoctorClinic)
                .Where(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1 &&
                    x.SessionDate == CairoTime.Today && x.IsActive)
                .OrderBy(x => x.StartTime).FirstAsync();
            sessionId = session.SessionID;
            Appointment Make(int patientId, int minute, int status)
            {
                var a = new Appointment
                {
                    DoctorID = session.DoctorID, ClinicID = session.ClinicID, PatientID = patientId,
                    BookedByUserID = PatientUserId, BookingStatusID = status,
                    AppointmentDate = session.SessionDate, AppointmentTime = new TimeOnly(9, 0).AddMinutes(minute),
                    DurationMinutes = session.DoctorClinic.ConsultationDurationMinutes,
                    ConsultationPrice = session.DoctorClinic.ConsultationPrice, QueueNumber = 700 + minute,
                    SessionID = sessionId
                };
                setup.Appointments.Add(a);
                return a;
            }
            var first = Make(PatientSelfId, 0, Lookup.Confirmed);
            var pendingPayment = Make(PatientSonId, 30, Lookup.Pending);
            await setup.SaveChangesAsync();
            appointmentId = first.AppointmentID;
            secondAppointmentId = pendingPayment.AppointmentID;
        }

        var observed = new List<(int Session, int CommittedEntries)>();
        var publisher = new DelegatePublisher(id =>
        {
            // A separate connection must already see the committed row when Publish runs.
            using var check = file.NewContext();
            observed.Add((id, check.QueueEntries.Count()));
        });
        await using (var db = file.NewContext())
        {
            var audit = new AuditService(db, new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity(new[]
                {
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, ReceptionUserId.ToString()),
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Receptionist")
                }, "test")));
            var service = new QueueService(db, TimeProvider.System, publisher);
            var entry = await service.CheckInAsync(appointmentId, audit);
            Assert.Equal(1, entry.TicketNumber);
            // Failed check-in (pending payment) rolls back and must not publish.
            var error = await Assert.ThrowsAsync<ApiException>(() => service.CheckInAsync(secondAppointmentId, audit));
            Assert.Equal("appointment_not_checkin_eligible", error.Message);
            // Invalid transition rolls back and must not publish.
            await Assert.ThrowsAsync<ApiException>(() => service.TransitionAsync(entry.Id, "complete", audit));
            // Successful transition publishes exactly once more.
            await service.SetStateAsync(sessionId, "open", audit);
            await service.CallNextAsync(sessionId, audit);
            await service.TransitionAsync(entry.Id, "start", audit);
            await service.TransitionAsync(entry.Id, "complete", audit);
        }
        Assert.NotEmpty(observed);
        Assert.All(observed, x => Assert.Equal(sessionId, x.Session));
        // Every publish observed the state committed by that operation (monotonically growing).
        Assert.Equal(observed.Select(x => x.CommittedEntries).OrderBy(x => x), observed.Select(x => x.CommittedEntries));
        Assert.Equal(1, observed[0].CommittedEntries);
        Assert.Equal(5, observed.Count); // check-in, open, call-next, start, complete

        // A throwing transport must not fail the committed service operation.
        int thirdAppointmentId;
        await using (var setup = file.NewContext())
        {
            var session = await setup.DoctorSessions.Include(x => x.DoctorClinic)
                .SingleAsync(x => x.SessionID == sessionId);
            var a = new Appointment
            {
                DoctorID = session.DoctorID, ClinicID = session.ClinicID, PatientID = PatientSelfId,
                BookedByUserID = PatientUserId, BookingStatusID = Lookup.Confirmed,
                AppointmentDate = session.SessionDate, AppointmentTime = new TimeOnly(11, 0),
                DurationMinutes = session.DoctorClinic.ConsultationDurationMinutes,
                ConsultationPrice = session.DoctorClinic.ConsultationPrice, QueueNumber = 800, SessionID = sessionId
            };
            setup.Appointments.Add(a);
            await setup.SaveChangesAsync();
            thirdAppointmentId = a.AppointmentID;
        }
        await using (var db = file.NewContext())
        {
            var audit = new AuditService(db, new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity(new[]
                {
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, ReceptionUserId.ToString()),
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Receptionist")
                }, "test")));
            // Queue is now Completed entry only, still Open, so check-in is accepted.
            var entry = await new QueueService(db, TimeProvider.System, new ThrowingPublisher())
                .CheckInAsync(thirdAppointmentId, audit);
            Assert.True(entry.Id > 0);
            using var check = file.NewContext();
            Assert.True(await check.QueueEntries.AnyAsync(x => x.Id == entry.Id));
        }
    }

    [Fact]
    public async Task ActualKestrel_FailedOperationsDoNotBroadcast_AndPublisherFailureNeverBreaksHttp()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false,
            configureServices: services =>
                services.AddSingleton<IQueueUpdatePublisher>(new ThrowingPublisher()));
        var (sessionId, appointmentId) = await SeedConfirmedTodayAsync(host);
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");

        // Check-in succeeds over HTTP and commits even though the realtime publisher throws.
        var checkedIn = await InvokeAsync(host, HttpMethod.Post, $"/api/appointments/{appointmentId}/status",
            receptionToken, new { status = "CheckedIn" });
        Assert.Equal(1, checkedIn.GetProperty("ticketNumber").GetInt32());
        var entryId = checkedIn.GetProperty("queueEntryId").GetInt32();
        await host.DbAsync(async db =>
        {
            Assert.Equal(ClinicQueueStates.Open,
                (await db.SessionQueues.AsNoTracking().SingleAsync(x => x.DoctorSessionId == sessionId)).Status);
            Assert.Equal(1, await db.QueueEntries.CountAsync());
            Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.QueueTicketIssued));
        });
        // A rejected transition still returns the domain error (409), not a transport error.
        using var rejected = new HttpRequestMessage(HttpMethod.Post, $"/api/queues/entries/{entryId}/complete");
        rejected.Headers.Authorization = new AuthenticationHeaderValue("Bearer", doctorToken);
        using var conflict = await host.Client.SendAsync(rejected);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    [Fact]
    public async Task ActualKestrel_ReconnectReconcilesAuthoritativeSnapshot_AndInvalidOperationsStaySilent()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false);
        var (sessionId, appointmentId) = await SeedConfirmedTodayAsync(host);
        var patientToken = await host.LoginAsync("patient@ehgezly.local");
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");

        var staffUpdates = Channel.CreateUnbounded<JsonElement>();
        var patientUpdates = Channel.CreateUnbounded<JsonElement>();
        var staff = BuildHub(host, receptionToken);
        var patient = BuildHub(host, patientToken);
        staff.On<JsonElement>(QueueRealtimeEvents.StaffUpdated, p => staffUpdates.Writer.TryWrite(p.Clone()));
        patient.On<JsonElement>(QueueRealtimeEvents.PatientUpdated, p => patientUpdates.Writer.TryWrite(p.Clone()));
        try
        {
            await staff.StartAsync();
            await staff.InvokeAsync<JsonElement>("SubscribeSession", sessionId);
            await patient.StartAsync();
            await patient.InvokeAsync<JsonElement>("SubscribeAppointment", appointmentId);

            // Invalid transition (complete a waiting entry) is rejected and broadcasts nothing.
            var checkedIn = await InvokeAsync(host, HttpMethod.Post, $"/api/appointments/{appointmentId}/status",
                receptionToken, new { status = "CheckedIn" });
            var entryId = checkedIn.GetProperty("queueEntryId").GetInt32();
            _ = await NextAsync(staffUpdates.Reader);
            _ = await NextAsync(patientUpdates.Reader);
            using (var rejected = new HttpRequestMessage(HttpMethod.Post, $"/api/queues/entries/{entryId}/complete"))
            {
                rejected.Headers.Authorization = new AuthenticationHeaderValue("Bearer", doctorToken);
                using var response = await host.Client.SendAsync(rejected);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            }
            await Task.Delay(400);
            Assert.False(staffUpdates.Reader.TryRead(out _));
            Assert.False(patientUpdates.Reader.TryRead(out _));

            // Drop both connections, mutate the queue while offline.
            await staff.StopAsync();
            await patient.StopAsync();
            await InvokeAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/call-next", doctorToken);
            await InvokeAsync(host, HttpMethod.Post, $"/api/queues/entries/{entryId}/start", doctorToken);

            // Reconnect: the subscribe acknowledgement is the authoritative current snapshot.
            await staff.StartAsync();
            var staffSnapshot = await staff.InvokeAsync<JsonElement>("SubscribeSession", sessionId);
            Assert.Equal(3, staffSnapshot.GetProperty("queueVersion").GetInt32());
            Assert.Equal("Open", staffSnapshot.GetProperty("status").GetString());
            Assert.Equal(1, staffSnapshot.GetProperty("currentTicketNumber").GetInt32());
            Assert.Equal("InConsultation", staffSnapshot.GetProperty("entries")[0].GetProperty("status").GetString());

            await patient.StartAsync();
            var patientSnapshot = await patient.InvokeAsync<JsonElement>("SubscribeAppointment", appointmentId);
            Assert.Equal(3, patientSnapshot.GetProperty("queueVersion").GetInt32());
            Assert.Equal("InConsultation", patientSnapshot.GetProperty("status").GetString());
            Assert.Equal(1, patientSnapshot.GetProperty("ticketNumber").GetInt32());

            // REST snapshot agrees with the hub snapshot (single source of truth).
            var rest = await InvokeAsync(host, HttpMethod.Get, $"/api/queues/sessions/{sessionId}", doctorToken);
            Assert.Equal(3, rest.GetProperty("queueVersion").GetInt32());
            Assert.Equal(3, rest.GetProperty("version").GetInt32());
            var restPatient = await InvokeAsync(host, HttpMethod.Get,
                $"/api/queues/appointments/{appointmentId}", patientToken);
            Assert.Equal(3, restPatient.GetProperty("queueVersion").GetInt32());

            // A live update after reconnect continues from the authoritative version.
            await InvokeAsync(host, HttpMethod.Post, $"/api/queues/entries/{entryId}/complete", doctorToken);
            var staffAfter = await NextVersionAsync(staffUpdates.Reader, 4);
            var patientAfter = await NextVersionAsync(patientUpdates.Reader, 4);
            Assert.Equal(4, staffAfter.GetProperty("queueVersion").GetInt32());
            Assert.Equal(4, patientAfter.GetProperty("queueVersion").GetInt32());
            Assert.Equal("Completed", patientAfter.GetProperty("status").GetString());
        }
        finally
        {
            await StopSafeAsync(patient);
            await StopSafeAsync(staff);
        }
    }
}
