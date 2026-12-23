using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.SignalR;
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

/// <summary>
/// Round 6E evidence on real Kestrel + real SQLite migrations: purpose-specific scoped display
/// pairing/tokens, PII-free display DTO, separate display group, committed-only updates,
/// reconnect/reconciliation, revocation/expiry, and additive migration upgrade safety.
/// </summary>
public sealed class Round6EQueueDisplayTests
{
    private static readonly string[] DisplayPayloadKeys =
    {
        "sessionId", "queueVersion", "queueStatus", "updatedAtUtc", "clinicName", "doctorName",
        "roomLabel", "currentTicketNumber", "currentEntryStatus", "upcomingTicketNumbers"
    };

    private static TestUtcClock DisplayClock() =>
        new(CairoTime.ToUtc(CairoTime.Today, new TimeOnly(10, 0)));

    private static async Task<int> CreateExplicitTodaySessionAsync(NotificationTestHost host,
        TimeOnly? start = null, TimeOnly? end = null)
    {
        var sessionId = 0;
        await host.DbAsync(async db =>
        {
            var session = new DoctorSession
            {
                DoctorID = Doctor1, ClinicID = Clinic1, SessionDate = CairoTime.Today,
                // 09:01 avoids the seeded 09:00 slot (unique session-slot index, Round 8).
                StartTime = start ?? new TimeOnly(9, 1), EndTime = end ?? new TimeOnly(21, 0),
                MaxPatients = 30, IsActive = true
            };
            db.DoctorSessions.Add(session);
            await db.SaveChangesAsync();
            sessionId = session.SessionID;
        });
        return sessionId;
    }

    private static async Task<int> SeedConfirmedInSessionAsync(NotificationTestHost host, int sessionId,
        int patientId = PatientSelfId, int timeOffsetMinutes = 0)
    {
        var appointmentId = 0;
        await host.DbAsync(async db =>
        {
            var session = await db.DoctorSessions.Include(x => x.DoctorClinic)
                .SingleAsync(x => x.SessionID == sessionId);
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
        return appointmentId;
    }

    private static async Task<(int SessionId, int AppointmentId)> SeedConfirmedTodayAsync(NotificationTestHost host,
        int patientId = PatientSelfId, int timeOffsetMinutes = 0)
    {
        var sessionId = 0;
        await host.DbAsync(async db =>
        {
            sessionId = await db.DoctorSessions
                .Where(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1 &&
                    x.SessionDate == CairoTime.Today && x.IsActive)
                .OrderBy(x => x.StartTime).Select(x => x.SessionID).FirstAsync();
        });
        var appointmentId = await SeedConfirmedInSessionAsync(host, sessionId, patientId, timeOffsetMinutes);
        return (sessionId, appointmentId);
    }

    private static async Task<int> OtherSessionAsync(NotificationTestHost host, int excludeSessionId)
    {
        var other = 0;
        await host.DbAsync(async db =>
        {
            other = await db.DoctorSessions.Where(x => x.SessionID != excludeSessionId && x.IsActive &&
                    x.ClinicID == Clinic1)
                .OrderBy(x => x.SessionID).Select(x => x.SessionID).FirstAsync();
        });
        return other;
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

    private static async Task<(int DeviceId, string Code)> CreatePairingAsync(NotificationTestHost host,
        string staffToken, int sessionId, string? label = "Waiting room TV", string? roomLabel = null)
    {
        var created = await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/display-pairing",
            staffToken, new { label, roomLabel });
        return (created.GetProperty("deviceId").GetInt32(), created.GetProperty("code").GetString()!);
    }

    private static async Task<(string Token, int DeviceId)> PairDisplayAsync(NotificationTestHost host,
        string staffToken, int sessionId, string? roomLabel = null)
    {
        var (deviceId, code) = await CreatePairingAsync(host, staffToken, sessionId, roomLabel: roomLabel);
        var paired = await OkAsync(host, HttpMethod.Post, "/api/display/pair", body: new { code });
        Assert.Equal(sessionId, paired.GetProperty("sessionId").GetInt32());
        return (paired.GetProperty("token").GetString()!, deviceId);
    }

    private static async Task<JsonElement> NextAsync(ChannelReader<JsonElement> reader, int timeoutMs = 10000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        return await reader.ReadAsync(cts.Token);
    }

    private static async Task AssertNoMessageAsync(ChannelReader<JsonElement> reader, int waitMs = 600)
    {
        using var cts = new CancellationTokenSource(waitMs);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.ReadAsync(cts.Token));
    }

    private static async Task StopSafeAsync(HubConnection connection)
    {
        try { if (connection.State != HubConnectionState.Disconnected) await connection.StopAsync(); }
        catch { /* best-effort cleanup */ }
        await connection.DisposeAsync();
    }

    private static void AssertDisplayPayload(JsonElement payload)
    {
        Assert.Equal(DisplayPayloadKeys.OrderBy(x => x),
            payload.EnumerateObject().Select(x => x.Name).OrderBy(x => x));
        Assert.True(payload.TryGetProperty("updatedAtUtc", out var updated));
        Assert.Equal(JsonValueKind.String, updated.ValueKind);
        Assert.True(DateTime.TryParse(updated.GetString(), out _));
        Assert.Equal(JsonValueKind.Array, payload.GetProperty("upcomingTicketNumbers").ValueKind);
        var raw = payload.GetRawText();
        foreach (var forbidden in new[]
                 {
                     "patientName", "fullName", "phone", "email", "patientId", "appointmentId", "entryId",
                     "visitReason", "notes", "payments", "refund", "comment", "entries", "patientsAhead",
                     "nextTicketNumber", "\"id\""
                 })
            Assert.DoesNotContain(forbidden, raw);
    }

    [Fact]
    public async Task DisplayAuth_IsScopedSingleUseAndSeparateFromStaffAndPatientAuth()
    {
        using var file = new FileTestDb();
        var clock = DisplayClock();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false, clock: clock);
        var sessionId = await CreateExplicitTodaySessionAsync(host);
        var appointmentId = await SeedConfirmedInSessionAsync(host, sessionId);
        var otherSessionId = await CreateExplicitTodaySessionAsync(host, new TimeOnly(8, 0), new TimeOnly(8, 30));
        var adminToken = await host.LoginAsync("admin@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");
        var otherDoctorToken = await host.LoginAsync("mona.ibrahim@ehgezly.local");
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var patientToken = await host.LoginAsync("patient@ehgezly.local");

        // Anonymous and patient callers cannot create display pairings; unrelated doctor is forbidden.
        var anonCreate = await SendAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/display-pairing",
            body: new { });
        Assert.Equal(HttpStatusCode.Unauthorized, anonCreate.Status);
        var patientCreate = await SendAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/display-pairing",
            patientToken, new { });
        Assert.Equal(HttpStatusCode.Forbidden, patientCreate.Status);
        var otherDoctorCreate = await SendAsync(host, HttpMethod.Post,
            $"/api/queues/sessions/{sessionId}/display-pairing", otherDoctorToken, new { });
        Assert.Equal(HttpStatusCode.Forbidden, otherDoctorCreate.Status);

        // Staff create a short-lived pairing code; only its hash is stored.
        var created = await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/display-pairing",
            doctorToken, new { label = "Lobby TV", roomLabel = "Consultation Room 2" });
        var deviceId = created.GetProperty("deviceId").GetInt32();
        var code = created.GetProperty("code").GetString()!;
        var expiresAt = created.GetProperty("expiresAtUtc").GetDateTimeOffset();
        Assert.Equal(8, code.Length);
        Assert.InRange(expiresAt - clock.GetUtcNow(), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(6));
        await host.DbAsync(async db =>
        {
            var stored = await db.QueueDisplayDevices.AsNoTracking().SingleAsync(x => x.Id == deviceId);
            Assert.Null(stored.TokenHash);
            Assert.NotEqual(code, stored.PairingCodeHash);
            Assert.Equal(64, stored.PairingCodeHash.Length);
            Assert.DoesNotContain(code, JsonSerializer.Serialize(stored));
            var queue = await db.SessionQueues.AsNoTracking().SingleAsync(x => x.DoctorSessionId == sessionId);
            Assert.Equal("Consultation Room 2", queue.DisplayRoomLabel);
        });

        // Invalid code and reused code are rejected with a generic error.
        var badPair = await SendAsync(host, HttpMethod.Post, "/api/display/pair", body: new { code = "ZZZZZZZZ" });
        Assert.Equal(HttpStatusCode.BadRequest, badPair.Status);
        Assert.Equal("invalid_pairing_code", badPair.Body.GetProperty("error").GetString());
        // Normalization tolerates lowercase and spaces/dashes, and pairing is single-use.
        var formatted = $"{code[..4].ToLowerInvariant()} - {code[4..].ToLowerInvariant()}";
        var paired = await OkAsync(host, HttpMethod.Post, "/api/display/pair", body: new { code = formatted });
        var displayToken = paired.GetProperty("token").GetString()!;
        Assert.StartsWith("egdisp_", displayToken);
        Assert.Equal(sessionId, paired.GetProperty("sessionId").GetInt32());
        Assert.InRange(paired.GetProperty("expiresAtUtc").GetDateTimeOffset() - clock.GetUtcNow(),
            TimeSpan.FromHours(11), TimeSpan.FromHours(13));
        var reuse = await SendAsync(host, HttpMethod.Post, "/api/display/pair", body: new { code });
        Assert.Equal(HttpStatusCode.BadRequest, reuse.Status);
        Assert.Equal("invalid_pairing_code", reuse.Body.GetProperty("error").GetString());

        await host.DbAsync(async db =>
        {
            var stored = await db.QueueDisplayDevices.AsNoTracking().SingleAsync(x => x.Id == deviceId);
            Assert.NotNull(stored.TokenHash);
            Assert.Equal(64, stored.TokenHash!.Length);
            Assert.NotEqual(displayToken, stored.TokenHash);
            Assert.DoesNotContain(displayToken, JsonSerializer.Serialize(stored));
            // Audit rows never carry the code or token.
            var audits = await db.AuditLogs.AsNoTracking()
                .Where(x => x.EntityType == "QueueDisplayDevice" && x.EntityId == deviceId.ToString()).ToListAsync();
            Assert.Contains(audits, x => x.Action == AuditActions.QueueDisplayPairingCreated && x.Outcome == AuditOutcomes.Success);
            Assert.Contains(audits, x => x.Action == AuditActions.QueueDisplayPaired && x.ActorRole == AuditService.AnonymousRole);
            var auditJson = JsonSerializer.Serialize(audits);
            Assert.DoesNotContain(code, auditJson);
            Assert.DoesNotContain(displayToken, auditJson);
        });

        // Display token reads only its own session snapshot and is rejected on staff/patient endpoints.
        var snapshot = await OkAsync(host, HttpMethod.Get, "/api/display/snapshot", displayToken);
        AssertDisplayPayload(snapshot);
        Assert.Equal(sessionId, snapshot.GetProperty("sessionId").GetInt32());
        Assert.Equal("Consultation Room 2", snapshot.GetProperty("roomLabel").GetString());
        Assert.Equal("NotStarted", snapshot.GetProperty("queueStatus").GetString());
        Assert.Equal(0, snapshot.GetProperty("queueVersion").GetInt32());
        Assert.False(snapshot.TryGetProperty("id", out _));

        foreach (var staffToken in new[] { adminToken, doctorToken, receptionToken })
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await SendAsync(host, HttpMethod.Get, "/api/display/snapshot", staffToken)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(host, HttpMethod.Get, "/api/display/snapshot", patientToken)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(host, HttpMethod.Get, "/api/display/snapshot")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(host, HttpMethod.Get, $"/api/queues/sessions/{sessionId}", displayToken)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(host, HttpMethod.Get, $"/api/queues/sessions/{sessionId}/displays", displayToken)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(host, HttpMethod.Get, $"/api/queues/appointments/{appointmentId}", displayToken)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(host, HttpMethod.Get, $"/api/me", displayToken)).Status);

        // Display device list is staff-scoped and exposes no hashes/tokens.
        var list = await OkAsync(host, HttpMethod.Get, $"/api/queues/sessions/{sessionId}/displays", receptionToken);
        var row = list.EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == deviceId);
        Assert.Equal("Active", row.GetProperty("status").GetString());
        Assert.Equal("Lobby TV", row.GetProperty("label").GetString());
        var listRaw = list.GetRawText().ToLowerInvariant();
        Assert.DoesNotContain("hash", listRaw);
        Assert.DoesNotContain(displayToken.ToLowerInvariant(), listRaw);
        var otherDoctorList = await SendAsync(host, HttpMethod.Get, $"/api/queues/sessions/{sessionId}/displays",
            otherDoctorToken);
        Assert.Equal(HttpStatusCode.Forbidden, otherDoctorList.Status);

        // Hub: display token can only SubscribeDisplay for its own session; staff/patient cannot use it.
        var displayHub = BuildHub(host, displayToken);
        var staffHub = BuildHub(host, receptionToken);
        var patientHub = BuildHub(host, patientToken);
        try
        {
            await displayHub.StartAsync();
            var deniedStaff = await Assert.ThrowsAsync<HubException>(() =>
                displayHub.InvokeAsync<JsonElement>("SubscribeSession", sessionId));
            Assert.Contains("queue_subscription_forbidden", deniedStaff.Message);
            var deniedPatient = await Assert.ThrowsAsync<HubException>(() =>
                displayHub.InvokeAsync<JsonElement>("SubscribeAppointment", appointmentId));
            Assert.Contains("queue_subscription_forbidden", deniedPatient.Message);
            var wrongSession = await Assert.ThrowsAsync<HubException>(() =>
                displayHub.InvokeAsync<JsonElement>("SubscribeDisplay", otherSessionId));
            Assert.Contains("queue_subscription_forbidden", wrongSession.Message);
            var displaySnapshot = await displayHub.InvokeAsync<JsonElement>("SubscribeDisplay", sessionId);
            AssertDisplayPayload(displaySnapshot);
            Assert.Equal(sessionId, displaySnapshot.GetProperty("sessionId").GetInt32());

            await staffHub.StartAsync();
            var staffDenied = await Assert.ThrowsAsync<HubException>(() =>
                staffHub.InvokeAsync<JsonElement>("SubscribeDisplay", sessionId));
            Assert.Contains("queue_subscription_forbidden", staffDenied.Message);
            await patientHub.StartAsync();
            var patientDenied = await Assert.ThrowsAsync<HubException>(() =>
                patientHub.InvokeAsync<JsonElement>("SubscribeDisplay", sessionId));
            Assert.Contains("queue_subscription_forbidden", patientDenied.Message);
        }
        finally
        {
            await StopSafeAsync(patientHub);
            await StopSafeAsync(staffHub);
            await StopSafeAsync(displayHub);
        }
    }

    [Fact]
    public async Task BrowserDisplayPairing_UsesHttpOnlySameOriginCookieAndReturnsNoCredentialBody()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false);
        var (sessionId, _) = await SeedConfirmedTodayAsync(host);
        var staffToken = await host.LoginAsync("reception@ehgezly.local");
        var (_, code) = await CreatePairingAsync(host, staffToken, sessionId);

        using var pair = new HttpRequestMessage(HttpMethod.Post, "/api/display/session")
        {
            Content = JsonContent.Create(new { code })
        };
        pair.Headers.TryAddWithoutValidation("Origin", host.Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        using var paired = await host.Client.SendAsync(pair);
        Assert.Equal(HttpStatusCode.OK, paired.StatusCode);
        var json = await paired.Content.ReadAsStringAsync();
        Assert.DoesNotContain("egdisp_", json);
        Assert.Contains("sessionId", json);
        Assert.True(paired.Headers.TryGetValues("Set-Cookie", out var cookies));
        var setCookie = Assert.Single(cookies!);
        Assert.Contains(QueueDisplayAuthentication.CookieName + "=egdisp_", setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);

        var credential = setCookie.Split(';', 2)[0];
        using var sessionRequest = new HttpRequestMessage(HttpMethod.Get, "/api/display/session");
        sessionRequest.Headers.TryAddWithoutValidation("Cookie", credential);
        using var session = await host.Client.SendAsync(sessionRequest);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        using var sessionJson = JsonDocument.Parse(await session.Content.ReadAsStringAsync());
        Assert.Equal(sessionId, sessionJson.RootElement.GetProperty("sessionId").GetInt32());
        Assert.DoesNotContain("egdisp_", sessionJson.RootElement.GetRawText());

        using var snapshotRequest = new HttpRequestMessage(HttpMethod.Get, "/api/display/snapshot");
        snapshotRequest.Headers.TryAddWithoutValidation("Cookie", credential);
        using var snapshot = await host.Client.SendAsync(snapshotRequest);
        Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
        using var snapshotJson = JsonDocument.Parse(await snapshot.Content.ReadAsStringAsync());
        AssertDisplayPayload(snapshotJson.RootElement);

        using var crossOriginRequest = new HttpRequestMessage(HttpMethod.Post, "/api/display/session")
        {
            Content = JsonContent.Create(new { code = "ABCDEFGH" })
        };
        crossOriginRequest.Headers.TryAddWithoutValidation("Origin", "https://attacker.example.invalid");
        using var crossOrigin = await host.Client.SendAsync(crossOriginRequest);
        Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);

        using var logoutRequest = new HttpRequestMessage(HttpMethod.Delete, "/api/display/session");
        using var logout = await host.Client.SendAsync(logoutRequest);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Contains(logout.Headers.GetValues("Set-Cookie"), value =>
            value.StartsWith(QueueDisplayAuthentication.CookieName + "=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisplayUpdates_AreCommittedPiiFreeAndIsolatedFromStaffAndPatientEvents()
    {
        using var file = new FileTestDb();
        var clock = DisplayClock();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false, clock: clock);
        var sessionId = await CreateExplicitTodaySessionAsync(host);
        var appointment1 = await SeedConfirmedInSessionAsync(host, sessionId, PatientSelfId, 0);
        var appointment2 = await SeedConfirmedInSessionAsync(host, sessionId, PatientSonId, 60);
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");
        var patientToken = await host.LoginAsync("patient@ehgezly.local");
        var (displayToken, _) = await PairDisplayAsync(host, receptionToken, sessionId, "Room A");

        var displayEvents = Channel.CreateUnbounded<JsonElement>();
        var displayWrongEvents = Channel.CreateUnbounded<string>();
        var staffEvents = Channel.CreateUnbounded<JsonElement>();
        var staffWrongEvents = Channel.CreateUnbounded<string>();
        var patientEvents = Channel.CreateUnbounded<JsonElement>();
        var patientWrongEvents = Channel.CreateUnbounded<string>();
        var display = BuildHub(host, displayToken);
        var staff = BuildHub(host, receptionToken);
        var patient = BuildHub(host, patientToken);
        display.On<JsonElement>(QueueRealtimeEvents.DisplayUpdated, p => displayEvents.Writer.TryWrite(p.Clone()));
        display.On<JsonElement>(QueueRealtimeEvents.StaffUpdated, _ => displayWrongEvents.Writer.TryWrite("staff"));
        display.On<JsonElement>(QueueRealtimeEvents.PatientUpdated, _ => displayWrongEvents.Writer.TryWrite("patient"));
        staff.On<JsonElement>(QueueRealtimeEvents.StaffUpdated, p => staffEvents.Writer.TryWrite(p.Clone()));
        staff.On<JsonElement>(QueueRealtimeEvents.DisplayUpdated, _ => staffWrongEvents.Writer.TryWrite("display"));
        patient.On<JsonElement>(QueueRealtimeEvents.PatientUpdated, p => patientEvents.Writer.TryWrite(p.Clone()));
        patient.On<JsonElement>(QueueRealtimeEvents.DisplayUpdated, _ => patientWrongEvents.Writer.TryWrite("display"));
        try
        {
            await display.StartAsync();
            await staff.StartAsync();
            await patient.StartAsync();

            // Display subscribes before any queue row exists: idle state, version 0.
            var initial = await display.InvokeAsync<JsonElement>("SubscribeDisplay", sessionId);
            AssertDisplayPayload(initial);
            Assert.Equal(0, initial.GetProperty("queueVersion").GetInt32());
            Assert.Equal("NotStarted", initial.GetProperty("queueStatus").GetString());
            Assert.Equal(JsonValueKind.Null, initial.GetProperty("currentTicketNumber").ValueKind);
            Assert.Equal(0, initial.GetProperty("upcomingTicketNumbers").GetArrayLength());
            var staffSnapshot = await staff.InvokeAsync<JsonElement>("SubscribeSession", sessionId);
            var version = staffSnapshot.GetProperty("queueVersion").GetInt32();
            await patient.InvokeAsync<JsonElement>("SubscribeAppointment", appointment1);

            // 1) Check-in commits and fans out to display/staff/patient as distinct payloads.
            await OkAsync(host, HttpMethod.Post, $"/api/appointments/{appointment1}/status", receptionToken,
                new { status = "CheckedIn" });
            version++;
            var d1 = await NextAsync(displayEvents.Reader);
            AssertDisplayPayload(d1);
            Assert.Equal(version, d1.GetProperty("queueVersion").GetInt32());
            Assert.Equal("Open", d1.GetProperty("queueStatus").GetString());
            Assert.Equal("Room A", d1.GetProperty("roomLabel").GetString());
            Assert.Equal(sessionId, d1.GetProperty("sessionId").GetInt32());
            Assert.Equal(1, d1.GetProperty("upcomingTicketNumbers")[0].GetInt32());
            Assert.Equal(JsonValueKind.Null, d1.GetProperty("currentTicketNumber").ValueKind);
            var s1 = await NextAsync(staffEvents.Reader);
            Assert.Equal(1, s1.GetProperty("waitingCount").GetInt32());
            var p1 = await NextAsync(patientEvents.Reader);
            Assert.Equal(appointment1, p1.GetProperty("appointmentId").GetInt32());
            Assert.Equal(version, p1.GetProperty("queueVersion").GetInt32());
            // Neither staff nor patient payload leaked into display, and display stayed separate.
            var d1Raw = d1.GetRawText();
            Assert.DoesNotContain("عمر", d1Raw);
            Assert.DoesNotContain("01000000002", d1Raw);
            Assert.DoesNotContain("patient@ehgezly.local", d1Raw);
            Assert.DoesNotContain($"\"appointmentId\":{appointment1}", d1Raw);
            Assert.DoesNotContain($"\"sessionId\":{sessionId},\"queueVersion\":{version},\"status\"", d1Raw);

            // 2) Second check-in: upcoming grows, versions stay monotonic.
            await OkAsync(host, HttpMethod.Post, $"/api/appointments/{appointment2}/status", receptionToken,
                new { status = "CheckedIn" });
            version++;
            var d2 = await NextAsync(displayEvents.Reader);
            AssertDisplayPayload(d2);
            Assert.Equal(version, d2.GetProperty("queueVersion").GetInt32());
            Assert.Equal(new[] { 1, 2 },
                d2.GetProperty("upcomingTicketNumbers").EnumerateArray().Select(x => x.GetInt32()).ToArray());
            await NextAsync(staffEvents.Reader);
            await NextAsync(patientEvents.Reader);

            // 3) Call-next, start, complete, pause, resume broadcast committed display state.
            var called = await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/call-next",
                doctorToken);
            var entryId = called.GetProperty("id").GetInt32();
            version++;
            var d3 = await NextAsync(displayEvents.Reader);
            AssertDisplayPayload(d3);
            Assert.Equal(version, d3.GetProperty("queueVersion").GetInt32());
            Assert.Equal(1, d3.GetProperty("currentTicketNumber").GetInt32());
            Assert.Equal("Called", d3.GetProperty("currentEntryStatus").GetString());
            Assert.Equal(new[] { 2 },
                d3.GetProperty("upcomingTicketNumbers").EnumerateArray().Select(x => x.GetInt32()).ToArray());
            await NextAsync(staffEvents.Reader);
            await NextAsync(patientEvents.Reader);

            await OkAsync(host, HttpMethod.Post, $"/api/queues/entries/{entryId}/start", doctorToken);
            version++;
            var d4 = await NextAsync(displayEvents.Reader);
            Assert.Equal(version, d4.GetProperty("queueVersion").GetInt32());
            Assert.Equal("InConsultation", d4.GetProperty("currentEntryStatus").GetString());
            await NextAsync(staffEvents.Reader);
            await NextAsync(patientEvents.Reader);

            await OkAsync(host, HttpMethod.Post, $"/api/queues/entries/{entryId}/complete", doctorToken);
            version++;
            var d5 = await NextAsync(displayEvents.Reader);
            Assert.Equal(version, d5.GetProperty("queueVersion").GetInt32());
            Assert.Equal(JsonValueKind.Null, d5.GetProperty("currentTicketNumber").ValueKind);
            Assert.Equal(new[] { 2 },
                d5.GetProperty("upcomingTicketNumbers").EnumerateArray().Select(x => x.GetInt32()).ToArray());
            await NextAsync(staffEvents.Reader);
            await NextAsync(patientEvents.Reader);

            await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/pause", receptionToken);
            version++;
            var d6 = await NextAsync(displayEvents.Reader);
            Assert.Equal("Paused", d6.GetProperty("queueStatus").GetString());
            Assert.Equal(JsonValueKind.Null, d6.GetProperty("currentTicketNumber").ValueKind);
            Assert.Equal(0, d6.GetProperty("upcomingTicketNumbers").GetArrayLength());
            await NextAsync(staffEvents.Reader);
            await NextAsync(patientEvents.Reader);

            // 4) Rolled-back transitions (409) must stay silent for every group and keep the DB version.
            var badTransition = await SendAsync(host, HttpMethod.Post, $"/api/queues/entries/{entryId}/complete",
                doctorToken);
            Assert.Equal(HttpStatusCode.Conflict, badTransition.Status);
            var badCall = await SendAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/call-next",
                doctorToken);
            Assert.Equal(HttpStatusCode.Conflict, badCall.Status);
            await AssertNoMessageAsync(displayEvents.Reader);
            await AssertNoMessageAsync(staffEvents.Reader);
            await AssertNoMessageAsync(patientEvents.Reader);
            await host.DbAsync(async db =>
            {
                var queue = await db.SessionQueues.AsNoTracking().SingleAsync(x => x.DoctorSessionId == sessionId);
                Assert.Equal(version, queue.Version);
            });

            // 5) Resume after rollback still commits with the next version.
            await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/resume", receptionToken);
            version++;
            var d7 = await NextAsync(displayEvents.Reader);
            AssertDisplayPayload(d7);
            Assert.Equal(version, d7.GetProperty("queueVersion").GetInt32());
            Assert.Equal("Open", d7.GetProperty("queueStatus").GetString());
            await NextAsync(staffEvents.Reader);
            await NextAsync(patientEvents.Reader);

            // 6) No cross-group event leakage observed at any point.
            await Task.Delay(250);
            Assert.False(displayWrongEvents.Reader.TryRead(out _));
            Assert.False(staffWrongEvents.Reader.TryRead(out _));
            Assert.False(patientWrongEvents.Reader.TryRead(out _));
            Assert.False(displayEvents.Reader.TryRead(out _));
        }
        finally
        {
            await StopSafeAsync(patient);
            await StopSafeAsync(staff);
            await StopSafeAsync(display);
        }
    }

    [Fact]
    public async Task DisplayReconnect_RefetchesAuthoritativeSnapshotAndContinuesVersions()
    {
        using var file = new FileTestDb();
        var clock = DisplayClock();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false, clock: clock);
        var sessionId = await CreateExplicitTodaySessionAsync(host);
        var appointmentId = await SeedConfirmedInSessionAsync(host, sessionId);
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var doctorToken = await host.LoginAsync("doctor@ehgezly.local");
        var (displayToken, _) = await PairDisplayAsync(host, receptionToken, sessionId, "Hall");

        // First display connection receives a committed check-in and call-next.
        var events1 = Channel.CreateUnbounded<JsonElement>();
        var first = BuildHub(host, displayToken);
        first.On<JsonElement>(QueueRealtimeEvents.DisplayUpdated, p => events1.Writer.TryWrite(p.Clone()));
        var version = 0;
        try
        {
            await first.StartAsync();
            var initial = await first.InvokeAsync<JsonElement>("SubscribeDisplay", sessionId);
            version = initial.GetProperty("queueVersion").GetInt32();

            await OkAsync(host, HttpMethod.Post, $"/api/appointments/{appointmentId}/status", receptionToken,
                new { status = "CheckedIn" });
            version++;
            var v1 = await NextAsync(events1.Reader);
            Assert.Equal(version, v1.GetProperty("queueVersion").GetInt32());
            Assert.Equal(new[] { 1 },
                v1.GetProperty("upcomingTicketNumbers").EnumerateArray().Select(x => x.GetInt32()).ToArray());

            await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/call-next", doctorToken);
            version++;
            var v2 = await NextAsync(events1.Reader);
            Assert.Equal(version, v2.GetProperty("queueVersion").GetInt32());
            Assert.Equal(1, v2.GetProperty("currentTicketNumber").GetInt32());
        }
        finally
        {
            await StopSafeAsync(first);
        }

        // While disconnected, another committed update is missed (call-next is idempotent on called;
        // use start on the called entry instead).
        var entryId = 0;
        await host.DbAsync(async db =>
        {
            entryId = await db.QueueEntries.Where(x => x.AppointmentId == appointmentId)
                .Select(x => x.Id).SingleAsync();
        });
        await OkAsync(host, HttpMethod.Post, $"/api/queues/entries/{entryId}/start", doctorToken);

        // REST snapshot is authoritative and reflects the missed version.
        var restSnapshot = await OkAsync(host, HttpMethod.Get, "/api/display/snapshot", displayToken);
        AssertDisplayPayload(restSnapshot);
        Assert.Equal(version + 1, restSnapshot.GetProperty("queueVersion").GetInt32());
        Assert.Equal("InConsultation", restSnapshot.GetProperty("currentEntryStatus").GetString());

        // Reconnect handshake returns the current snapshot; subsequent events continue from it.
        var events2 = Channel.CreateUnbounded<JsonElement>();
        var second = BuildHub(host, displayToken);
        second.On<JsonElement>(QueueRealtimeEvents.DisplayUpdated, p => events2.Writer.TryWrite(p.Clone()));
        try
        {
            await second.StartAsync();
            var snapshot = await second.InvokeAsync<JsonElement>("SubscribeDisplay", sessionId);
            AssertDisplayPayload(snapshot);
            Assert.Equal(version + 1, snapshot.GetProperty("queueVersion").GetInt32());
            Assert.Equal("InConsultation", snapshot.GetProperty("currentEntryStatus").GetString());
            Assert.Equal("InConsultation", restSnapshot.GetProperty("currentEntryStatus").GetString());
            Assert.True(snapshot.GetProperty("updatedAtUtc").GetDateTime() >=
                        restSnapshot.GetProperty("updatedAtUtc").GetDateTime());

            await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/pause", receptionToken);
            var next = await NextAsync(events2.Reader);
            Assert.Equal(version + 2, next.GetProperty("queueVersion").GetInt32());
            Assert.Equal("Paused", next.GetProperty("queueStatus").GetString());
        }
        finally
        {
            await StopSafeAsync(second);
        }
    }

    [Fact]
    public async Task DisplaySnapshot_ElapsedSessionRemainsClosed_WithControlledClock()
    {
        using var file = new FileTestDb();
        var clock = DisplayClock();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false, clock: clock);
        var sessionId = await CreateExplicitTodaySessionAsync(host);
        var appointmentId = await SeedConfirmedInSessionAsync(host, sessionId);
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var (displayToken, _) = await PairDisplayAsync(host, receptionToken, sessionId, "Hall");
        await OkAsync(host, HttpMethod.Post, $"/api/appointments/{appointmentId}/status", receptionToken,
            new { status = "CheckedIn" });

        var open = await OkAsync(host, HttpMethod.Get, "/api/display/snapshot", displayToken);
        AssertDisplayPayload(open);
        Assert.Equal("Open", open.GetProperty("queueStatus").GetString());
        Assert.Equal(new[] { 1 },
            open.GetProperty("upcomingTicketNumbers").EnumerateArray().Select(x => x.GetInt32()).ToArray());

        // Advance the controlled clock past the explicit session end (21:00 Cairo); display must close.
        clock.Advance(TimeSpan.FromHours(11).Add(TimeSpan.FromMinutes(5)));
        var closed = await OkAsync(host, HttpMethod.Get, "/api/display/snapshot", displayToken);
        AssertDisplayPayload(closed);
        Assert.Equal("Closed", closed.GetProperty("queueStatus").GetString());
        Assert.Equal(JsonValueKind.Null, closed.GetProperty("currentTicketNumber").ValueKind);
        Assert.Equal(JsonValueKind.Null, closed.GetProperty("currentEntryStatus").ValueKind);
        Assert.Equal(0, closed.GetProperty("upcomingTicketNumbers").GetArrayLength());
    }

    [Fact]
    public async Task DisplayRevocationAndExpiry_CutOffRestAndRealtimeAccess()
    {
        using var file = new FileTestDb();
        var clock = new TestUtcClock(DateTimeOffset.UtcNow);
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false, jobs: false, clock: clock);
        var (sessionId, _) = await SeedConfirmedTodayAsync(host);
        var otherSessionId = await OtherSessionAsync(host, sessionId);
        var receptionToken = await host.LoginAsync("reception@ehgezly.local");
        var otherDoctorToken = await host.LoginAsync("mona.ibrahim@ehgezly.local");
        await OkAsync(host, HttpMethod.Get, $"/api/queues/sessions/{sessionId}", receptionToken); // creates queue row v0

        // Pairing codes expire and cannot be exchanged after the configured window.
        var (_, expiredCode) = await CreatePairingAsync(host, receptionToken, sessionId);
        clock.Advance(TimeSpan.FromMinutes(6));
        var expiredPair = await SendAsync(host, HttpMethod.Post, "/api/display/pair", body: new { code = expiredCode });
        Assert.Equal(HttpStatusCode.BadRequest, expiredPair.Status);
        Assert.Equal("invalid_pairing_code", expiredPair.Body.GetProperty("error").GetString());

        var (token1, device1) = await PairDisplayAsync(host, receptionToken, sessionId, "TV 1");
        var (token2, device2) = await PairDisplayAsync(host, receptionToken, sessionId, "TV 2");

        var events1 = Channel.CreateUnbounded<JsonElement>();
        var revoked1 = Channel.CreateUnbounded<JsonElement>();
        var events2 = Channel.CreateUnbounded<JsonElement>();
        var revoked2 = Channel.CreateUnbounded<JsonElement>();
        var display1 = BuildHub(host, token1);
        var display2 = BuildHub(host, token2);
        display1.On<JsonElement>(QueueRealtimeEvents.DisplayUpdated, p => events1.Writer.TryWrite(p.Clone()));
        display1.On<JsonElement>(QueueRealtimeEvents.DisplayAccessRevoked, p => revoked1.Writer.TryWrite(p.Clone()));
        display2.On<JsonElement>(QueueRealtimeEvents.DisplayUpdated, p => events2.Writer.TryWrite(p.Clone()));
        display2.On<JsonElement>(QueueRealtimeEvents.DisplayAccessRevoked, p => revoked2.Writer.TryWrite(p.Clone()));
        try
        {
            await display1.StartAsync();
            await display2.StartAsync();
            await display1.InvokeAsync<JsonElement>("SubscribeDisplay", sessionId);
            await display2.InvokeAsync<JsonElement>("SubscribeDisplay", sessionId);

            await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/open", receptionToken);
            Assert.Equal(1, (await NextAsync(events1.Reader)).GetProperty("queueVersion").GetInt32());
            Assert.Equal(1, (await NextAsync(events2.Reader)).GetProperty("queueVersion").GetInt32());

            // Cross-session revoke is rejected (scoped), unrelated staff is forbidden.
            var wrongSessionRevoke = await SendAsync(host, HttpMethod.Post,
                $"/api/queues/sessions/{otherSessionId}/displays/{device1}/revoke", receptionToken);
            Assert.Equal(HttpStatusCode.NotFound, wrongSessionRevoke.Status);
            var wrongStaffRevoke = await SendAsync(host, HttpMethod.Post,
                $"/api/queues/sessions/{sessionId}/displays/{device1}/revoke", otherDoctorToken);
            Assert.Equal(HttpStatusCode.Forbidden, wrongStaffRevoke.Status);

            // Revoke display 1: live connection is removed and notified; REST is denied.
            var revokedRow = await OkAsync(host, HttpMethod.Post,
                $"/api/queues/sessions/{sessionId}/displays/{device1}/revoke", receptionToken);
            Assert.Equal("Revoked", revokedRow.GetProperty("status").GetString());
            var revokedNotice = await NextAsync(revoked1.Reader);
            Assert.Equal("access_revoked", revokedNotice.GetProperty("reason").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await SendAsync(host, HttpMethod.Get, "/api/display/snapshot", token1)).Status);

            // Next committed update reaches only the active display 2.
            await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/pause", receptionToken);
            var v2 = await NextAsync(events2.Reader);
            Assert.Equal(2, v2.GetProperty("queueVersion").GetInt32());
            await AssertNoMessageAsync(events1.Reader, 700);

            // Revoked token cannot open a new hub connection.
            var revokedReconnect = BuildHub(host, token1);
            try
            {
                await Assert.ThrowsAnyAsync<Exception>(() => revokedReconnect.StartAsync());
            }
            finally
            {
                await revokedReconnect.DisposeAsync();
            }

            // Expire display 2: next broadcast prunes it and never delivers queue data.
            clock.Advance(TimeSpan.FromHours(13));
            await OkAsync(host, HttpMethod.Post, $"/api/queues/sessions/{sessionId}/resume", receptionToken);
            var expiredNotice = await NextAsync(revoked2.Reader);
            Assert.Equal("access_revoked", expiredNotice.GetProperty("reason").GetString());
            await AssertNoMessageAsync(events2.Reader, 700);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await SendAsync(host, HttpMethod.Get, "/api/display/snapshot", token2)).Status);

            await host.DbAsync(async db =>
            {
                var first = await db.QueueDisplayDevices.AsNoTracking().SingleAsync(x => x.Id == device1);
                var second = await db.QueueDisplayDevices.AsNoTracking().SingleAsync(x => x.Id == device2);
                Assert.NotNull(first.RevokedAtUtc);
                Assert.Null(second.RevokedAtUtc);
                Assert.NotNull(second.ExpiresAtUtc);
                var audits = await db.AuditLogs.AsNoTracking()
                    .Where(x => x.Action == AuditActions.QueueDisplayRevoked).ToListAsync();
                Assert.Contains(audits, x => x.EntityId == device1.ToString());
                Assert.DoesNotContain(device2.ToString(), JsonSerializer.Serialize(audits.Select(x => x.EntityId).ToList()));
            });
        }
        finally
        {
            await StopSafeAsync(display2);
            await StopSafeAsync(display1);
        }
    }

    [Fact]
    public async Task Round6E_MigrationUpgradesRound6ADatabaseWithExistingQueueRows()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ehgezly-r6e-upgrade-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={path}")
                .AddInterceptors(new SqlitePragmaInterceptor())
                .Options;
            await using (var db = new AppDbContext(options))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync("20261221200522_Round6AClinicQueues");
                Assert.Equal(new[] { "20261221200522_Round6AClinicQueues" },
                    (await db.Database.GetAppliedMigrationsAsync()).TakeLast(1).ToArray());
                await TestKit.SeedLegacyDemoRowsAsync(db);
                var sessionId = await db.DoctorSessions.OrderBy(x => x.SessionID).Select(x => x.SessionID).FirstAsync();
                // Raw SQL against the Round 6A schema (the current EF model already has the new column).
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "SessionQueues" ("DoctorSessionId", "Status", "NextTicketNumber", "CreatedAtUtc", "OpenedAtUtc", "Version")
                    VALUES ({sessionId}, 'Open', 4, '2026-12-22 08:00:00', '2026-12-22 08:05:00', 3)
                    """);
                db.ChangeTracker.Clear();
            }

            await using (var db = new AppDbContext(options))
            {
                var upgraded = await DatabaseMigrator.ApplyPendingMigrationsAsync(db, true);
                Assert.Equal(new[] { "20261222111050_Round6EDisplayAuth", "20261222155125_Round7ADoctorWorkspace", "20261223035544_Round7BCaseManagement" },
                    upgraded.Take(3).ToArray());
                var queue = await db.SessionQueues.AsNoTracking().SingleAsync();
                Assert.Equal(3, queue.Version);
                Assert.Equal(4, queue.NextTicketNumber);
                Assert.Equal(ClinicQueueStates.Open, queue.Status);
                Assert.Null(queue.DisplayRoomLabel);
                Assert.Equal(0, await db.QueueDisplayDevices.CountAsync());
                db.QueueDisplayDevices.Add(new QueueDisplayDevice
                {
                    DoctorSessionId = queue.DoctorSessionId,
                    Label = "Upgrade TV",
                    CreatedAtUtc = DateTime.UtcNow,
                    PairingCodeHash = new string('a', 64),
                    PairingExpiresAtUtc = DateTime.UtcNow.AddMinutes(5)
                });
                await db.SaveChangesAsync();
                var indexes = await db.Database
                    .SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='index' AND tbl_name='QueueDisplayDevices'")
                    .ToListAsync();
                Assert.Contains("IX_QueueDisplayDevices_DoctorSessionId", indexes);
                Assert.Contains("IX_QueueDisplayDevices_PairingCodeHash", indexes);
                Assert.Contains("IX_QueueDisplayDevices_TokenHash", indexes);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch { /* best effort temp cleanup */ }
            }
        }
    }
}
