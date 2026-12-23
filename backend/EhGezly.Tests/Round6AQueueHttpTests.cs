using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>
/// Gate 1 HTTP evidence on real Kestrel: queue endpoint authentication, role and clinic
/// scoping, patient projection privacy, and appointment lifecycle integration.
/// </summary>
public sealed class Round6AQueueHttpTests
{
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
                QueueNumber = 900 + timeOffsetMinutes, SessionID = sessionId
            };
            db.Appointments.Add(appointment);
            await db.SaveChangesAsync();
            appointmentId = appointment.AppointmentID;
        });
        return (sessionId, appointmentId);
    }

    private static async Task<string> LoginAsync(NotificationTestHost host, string email, string password)
    {
        using var response = await host.Client.PostAsJsonAsync("/api/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("token").GetString()!;
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string? token = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    [Fact]
    public async Task ActualHttp_QueueAuthorizationPrivacyAndLifecycle()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false);
        const string syntheticPassword = "Synthetic!12345";

        // A second receptionist scoped to clinic 2 only.
        await host.DbAsync(async db =>
        {
            var hasher = new PasswordHasher<User>();
            var user = new User { FullName = "Clinic Two Reception", Email = "clinic2-rec@example.test", Phone = "01099990001" };
            user.PasswordHash = hasher.HashPassword(user, syntheticPassword);
            user.UserRoles.Add(new UserRole { RoleID = Lookup.RoleReceptionist });
            var receptionist = new Receptionist { User = user };
            receptionist.ClinicReceptionists.Add(new ClinicReceptionist { ClinicID = 2 });
            db.Receptionists.Add(receptionist);
            await db.SaveChangesAsync();
        });

        var (sessionId, appointmentId) = await SeedConfirmedTodayAsync(host);
        var (_, secondAppointmentId) = await SeedConfirmedTodayAsync(host, PatientSonId, 60);

        // Unauthenticated calls are rejected everywhere.
        using (var r = await host.Client.GetAsync($"/api/queues/sessions/{sessionId}"))
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        using (var r = await host.Client.GetAsync($"/api/queues/appointments/{appointmentId}"))
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        using (var r = await host.Client.PostAsJsonAsync($"/api/appointments/{appointmentId}/status", new { status = "CheckedIn" }))
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

        var patientToken = await host.LoginAsync("patient@ehgezly.local");
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");
        var otherDoctorToken = await host.LoginAsync("mona.ibrahim@ehgezly.local");
        var clinic2Token = await LoginAsync(host, "clinic2-rec@example.test", syntheticPassword);
        var adminToken = await host.LoginAsync("admin@ehgezly.local");

        // Patient cannot use staff queue surfaces or check in; no ticket before check-in.
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Get, $"/api/queues/sessions/{sessionId}", patientToken)))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/sessions/{sessionId}/open", patientToken)))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Get, $"/api/queues/appointments/{appointmentId}", patientToken)))
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/appointments/{appointmentId}/status", patientToken,
                   new { status = "CheckedIn" })))
            Assert.True(r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden);

        // Wrong-doctor and wrong-clinic staff are forbidden (403, not a leaked 404).
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Get, $"/api/queues/sessions/{sessionId}", otherDoctorToken)))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/sessions/{sessionId}/call-next", otherDoctorToken)))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Get, $"/api/queues/sessions/{sessionId}", clinic2Token)))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/sessions/{sessionId}/open", clinic2Token)))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/appointments/{secondAppointmentId}/status", clinic2Token,
                   new { status = "CheckedIn" })))
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        // Authorized receptionist check-in is idempotent and issues one stable ticket.
        JsonElement checkedIn;
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/appointments/{appointmentId}/status", receptionToken,
                   new { status = "CheckedIn" })))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            checkedIn = await r.Content.ReadFromJsonAsync<JsonElement>();
        }
        Assert.Equal(1, checkedIn.GetProperty("ticketNumber").GetInt32());
        var entryId = checkedIn.GetProperty("queueEntryId").GetInt32();
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/appointments/{appointmentId}/status", receptionToken,
                   new { status = "CheckedIn" })))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var replay = await r.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, replay.GetProperty("ticketNumber").GetInt32());
            Assert.Equal(entryId, replay.GetProperty("queueEntryId").GetInt32());
        }

        // Staff snapshot exposes only anonymous queue data, never patient identity or clinical fields.
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Get, $"/api/queues/sessions/{sessionId}", receptionToken)))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var raw = await r.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            Assert.Equal("Open", root.GetProperty("status").GetString());
            Assert.Equal(1, root.GetProperty("entries").GetArrayLength());
            var entry = root.GetProperty("entries")[0];
            Assert.Equal(1, entry.GetProperty("ticketNumber").GetInt32());
            foreach (var forbidden in new[] { "patientName", "phone", "email", "visitReason", "notes", "payments", "fullName" })
                Assert.False(entry.TryGetProperty(forbidden, out _), $"staff snapshot leaked {forbidden}");
            Assert.DoesNotContain("عمر", raw);
            Assert.DoesNotContain("01000000002", raw);
        }

        // Patient projection is owner-only and contains no PII.
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Get, $"/api/queues/appointments/{appointmentId}", patientToken)))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var raw = await r.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            var own = doc.RootElement;
            Assert.Equal(1, own.GetProperty("ticketNumber").GetInt32());
            Assert.Equal("Waiting", own.GetProperty("status").GetString());
            Assert.Equal("Open", own.GetProperty("queueStatus").GetString());
            Assert.Equal(0, own.GetProperty("patientsAhead").GetInt32());
            foreach (var forbidden in new[] { "patientName", "phone", "email", "visitReason", "notes", "payments", "fullName", "entries", "ownerUserId" })
                Assert.False(own.TryGetProperty(forbidden, out _), $"patient projection leaked {forbidden}");
            Assert.DoesNotContain("عمر", raw);
            Assert.DoesNotContain("01000000002", raw);
        }
        // A different patient cannot read this appointment's queue status.
        using (var register = await host.Client.PostAsJsonAsync("/api/auth/register", new
        {
            fullName = "Queue Outsider", email = "queue-outsider@example.test", phone = "01099887733", password = syntheticPassword
        }))
        {
            Assert.Equal(HttpStatusCode.OK, register.StatusCode);
            var account = await register.Content.ReadFromJsonAsync<JsonElement>();
            var outsiderToken = account.GetProperty("token").GetString()!;
            using var denied = await host.Client.SendAsync(Request(HttpMethod.Get,
                $"/api/queues/appointments/{appointmentId}", outsiderToken));
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using var deniedStaff = await host.Client.SendAsync(Request(HttpMethod.Get,
                $"/api/queues/sessions/{sessionId}", outsiderToken));
            Assert.Equal(HttpStatusCode.Forbidden, deniedStaff.StatusCode);
        }

        // Doctor cannot open/close or skip; receptionist cannot start/complete.
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/sessions/{sessionId}/open", doctorToken)))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/entries/{entryId}/skip", doctorToken)))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/entries/{entryId}/start", receptionToken)))
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);

        // Receptionist opens, doctor calls next and starts/completes through the queue engine.
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/sessions/{sessionId}/open", receptionToken)))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/sessions/{sessionId}/call-next", doctorToken)))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var called = await r.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(entryId, called.GetProperty("id").GetInt32());
            Assert.Equal("Called", called.GetProperty("status").GetString());
        }
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/entries/{entryId}/start", doctorToken)))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("InConsultation", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        }
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/entries/{entryId}/complete", doctorToken)))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("Completed", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        }
        // Completing twice is rejected by state, not silently accepted.
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Post, $"/api/queues/entries/{entryId}/complete", doctorToken)))
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);

        // PlatformAdmin follows existing administrative rules (can view any session).
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Get, $"/api/queues/sessions/{sessionId}", adminToken)))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        // Patient projection reflects terminal state and appointment row matches queue state.
        using (var r = await host.Client.SendAsync(Request(HttpMethod.Get, $"/api/queues/appointments/{appointmentId}", patientToken)))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var own = await r.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Completed", own.GetProperty("status").GetString());
        }
        await host.DbAsync(async db =>
        {
            var appointment = await db.Appointments.AsNoTracking().SingleAsync(x => x.AppointmentID == appointmentId);
            Assert.Equal(Lookup.Completed, appointment.BookingStatusID);
            var entry = await db.QueueEntries.AsNoTracking().SingleAsync(x => x.Id == entryId);
            Assert.Equal(ClinicQueueStates.Completed, entry.Status);
            Assert.NotNull(entry.ConsultationStartedAtUtc);
            Assert.NotNull(entry.ConsultationCompletedAtUtc);
            Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.QueueTicketIssued &&
                x.EntityId == appointmentId.ToString()));
            Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.ConsultationCompleted));
            Assert.Equal(1, await db.QueueEntries.CountAsync());
        });
    }
}
