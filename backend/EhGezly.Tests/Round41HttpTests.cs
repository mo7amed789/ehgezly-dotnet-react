using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EhGezly.Tests;

public sealed class Round41HttpTests
{
    [Fact]
    public async Task PasswordRecovery_RealHttpHostedCapture_LoginAndSingleUse_NoDemoToken()
    {
        using var file = new FileTestDb();
        var gate = new GateCaptureSender();
        await using var host = await NotificationTestHost.StartAsync(file, gate);
        const string email = "recovery@example.test";
        const string oldPassword = "SyntheticOld!123";
        using var registration = await host.Client.PostAsJsonAsync("/api/auth/register", new
        {
            fullName = "Synthetic Recovery", email, phone = "01099988776", password = oldPassword
        });
        Assert.Equal(HttpStatusCode.OK, registration.StatusCode);
        var account = await registration.Content.ReadFromJsonAsync<JsonElement>();
        var userId = account.GetProperty("user").GetProperty("id").GetInt32();
        host.Authorize(account.GetProperty("token").GetString()!);
        using var preferences = await host.Client.PutAsJsonAsync("/api/notifications/preferences", new
        {
            preferredLanguage = "en", emailRemindersEnabled = false, emailUpdatesEnabled = false
        });
        Assert.Equal(HttpStatusCode.OK, preferences.StatusCode);
        using var unknown = await host.Client.PostAsJsonAsync("/api/auth/forgot-password", new { email = "unknown@example.test" });
        using var known = await host.Client.PostAsJsonAsync("/api/auth/forgot-password", new { email });
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await known.Content.ReadAsStringAsync());
        var generic = await known.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, generic.GetProperty("demo").ValueKind);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await host.DbAsync(async db =>
        {
            var intent = await db.NotificationOutbox.SingleAsync();
            Assert.Equal("Processing", intent.Status);
            Assert.NotNull(intent.LeaseId);
            Assert.NotNull(intent.LeaseExpiresAtUtc);
        });
        gate.Release.TrySetResult();
        await NotificationTestHost.UntilAsync(async () =>
        {
            bool sent = false;
            await host.DbAsync(async db => sent = await db.NotificationOutbox.AnyAsync(x => x.Status == "Sent"));
            return sent;
        });
        var message = Assert.Single(gate.Store.Messages);
        Assert.Equal(email, message.To);
        Assert.Contains("dir=\"ltr\"", message.HtmlBody);
        // Never include the captured body, link or token in assertion failure output.
        var line = message.TextBody.Split('\n').Single(x => x.StartsWith("https://app.example.test/", StringComparison.Ordinal));
        var uri = new Uri(line);
        Assert.Equal("app.example.test", uri.Host);
        var token = Uri.UnescapeDataString(uri.Query["?token=".Length..]);
        await host.DbAsync(async db =>
        {
            var outbox = await db.NotificationOutbox.SingleAsync();
            Assert.True(!outbox.PayloadJson.Contains(token, StringComparison.Ordinal), "Token leaked to outbox");
            var notifications = await db.Notifications.Where(x => x.UserID == userId).ToListAsync();
            Assert.True(notifications.All(x => !x.Body.Contains(token, StringComparison.Ordinal)), "Token leaked to notification");
            var audit = await db.AuditLogs.Select(x => x.DetailsJson).ToListAsync();
            Assert.True(audit.All(x => x is null || !x.Contains(token, StringComparison.Ordinal)), "Token leaked to audit");
            Assert.Null(outbox.LeaseId);
            Assert.NotNull(outbox.SentAtUtc);
        });
        using var page = await host.Client.GetAsync(uri.AbsolutePath);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        using var reset = await host.Client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "SyntheticNew!123" });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        using var replay = await host.Client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = "SyntheticOther!123" });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        using var oldLogin = await host.Client.PostAsJsonAsync("/api/auth/login", new { email, password = oldPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(await host.LoginAsync(email, "SyntheticNew!123")));
        Assert.Single(gate.Store.Messages);
    }

    [Fact]
    public async Task NotificationHttp_AuthenticationOwnershipPaginationPreferencesAndAdminMetrics()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, enabled: false);
        foreach (var path in new[] { "/api/notifications", "/api/notifications/unread-count", "/api/notifications/preferences", "/api/admin/notification-delivery" })
        {
            using var denied = await host.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        int foreignId = 0;
        await host.DbAsync(async db =>
        {
            for (var i = 0; i < 5; i++) db.Notifications.Add(new Notification { UserID = TestKit.PatientUserId, Title = "Synthetic", Body = "Test" });
            var foreign = new Notification { UserID = TestKit.AdminUserId, Title = "Private", Body = "Test" };
            db.Notifications.Add(foreign);
            await db.SaveChangesAsync();
            foreignId = foreign.NotificationID;
        });
        host.Authorize(await host.LoginAsync("patient@ehgezly.local"));
        using var foreignRead = await host.Client.PostAsJsonAsync($"/api/notifications/{foreignId}/read", new { });
        Assert.Equal(HttpStatusCode.NotFound, foreignRead.StatusCode);
        var first = await host.Client.GetFromJsonAsync<JsonElement>("/api/notifications?pageSize=2");
        Assert.Equal(2, first.GetArrayLength());
        var id = first[0].GetProperty("id").GetInt32();
        for (var i = 0; i < 2; i++)
        {
            using var read = await host.Client.PostAsJsonAsync($"/api/notifications/{id}/read", new { });
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }
        var count = await host.Client.GetFromJsonAsync<JsonElement>("/api/notifications/unread-count");
        Assert.Equal(4, count.GetProperty("count").GetInt32());
        var next = await host.Client.GetFromJsonAsync<JsonElement>($"/api/notifications?pageSize=2&beforeId={first[1].GetProperty("id").GetInt32()}");
        Assert.True(next.EnumerateArray().All(x => x.GetProperty("id").GetInt32() < first[1].GetProperty("id").GetInt32()));
        foreach (var query in new[] { "pageSize=0", "pageSize=101", "beforeId=0", "pageSize=bad" })
        {
            using var invalid = await host.Client.GetAsync("/api/notifications?" + query);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var invalidLanguage = await host.Client.PutAsJsonAsync("/api/notifications/preferences", new { preferredLanguage = "fr" });
        Assert.Equal(HttpStatusCode.BadRequest, invalidLanguage.StatusCode);
        using var nullLanguage = await host.Client.PutAsJsonAsync("/api/notifications/preferences", new { preferredLanguage = (string?)null });
        Assert.Equal(HttpStatusCode.BadRequest, nullLanguage.StatusCode);
        using var all = await host.Client.PostAsJsonAsync("/api/notifications/read-all", new { });
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        count = await host.Client.GetFromJsonAsync<JsonElement>("/api/notifications/unread-count");
        Assert.Equal(0, count.GetProperty("count").GetInt32());
        await host.DbAsync(async db => Assert.False((await db.Notifications.SingleAsync(x => x.NotificationID == foreignId)).IsRead));
        using var forbidden = await host.Client.GetAsync("/api/admin/notification-delivery");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        host.Authorize(await host.LoginAsync("admin@ehgezly.local"));
        var metrics = await host.Client.GetFromJsonAsync<JsonElement>("/api/admin/notification-delivery");
        Assert.False(metrics.GetProperty("emailEnabled").GetBoolean());
        Assert.False(metrics.TryGetProperty("recipient", out _));
        foreach (var field in new[] { "status", "db", "utc", "lastSessionSyncUtc" })
        {
            var health = await host.Client.GetFromJsonAsync<JsonElement>("/api/health");
            Assert.True(health.TryGetProperty(field, out _));
        }
    }

    [Fact]
    public async Task ActualHostRestart_RecoversPendingExpiredLeaseAndPreservesTerminalAndFutureRetry()
    {
        using var file = new FileTestDb();
        var clock = new TestUtcClock(DateTimeOffset.UtcNow);
        var store = new CaptureEmailStore();
        await using (var host = await NotificationTestHost.StartAsync(file, new CaptureEmailSender(store), clock, enabled: false))
        {
            await host.DbAsync(async db =>
            {
                foreach (var status in new[] { "Pending", "Processing", "Sent", "DeadLetter", "Pending" })
                    db.NotificationOutbox.Add(new NotificationOutbox
                    {
                        RecipientUserID = TestKit.PatientUserId, EventType = "Synthetic", TemplateKey = "generic_notification",
                        PayloadJson = "{\"title\":\"Test\",\"body\":\"Restart\"}", Status = status,
                        LeaseId = status == "Processing" ? "abandoned" : null,
                        LeaseExpiresAtUtc = status == "Processing" ? clock.GetUtcNow().UtcDateTime.AddSeconds(-1) : null,
                        AvailableAtUtc = clock.GetUtcNow().UtcDateTime.AddSeconds(-1)
                    });
                await db.SaveChangesAsync();
                var future = await db.NotificationOutbox.OrderByDescending(x => x.Id).FirstAsync();
                future.AvailableAtUtc = clock.GetUtcNow().UtcDateTime.AddHours(1);
                future.AttemptCount = 1;
                await db.SaveChangesAsync();
            });
            Assert.Empty(store.Messages);
        }
        await using (var restarted = await NotificationTestHost.StartAsync(file, new CaptureEmailSender(store), clock))
        {
            await NotificationTestHost.UntilAsync(async () =>
            {
                bool done = false;
                await restarted.DbAsync(async db => done = await db.NotificationOutbox.CountAsync(x => x.Status == "Sent") == 3);
                return done;
            });
            Assert.Equal(2, store.Messages.Count);
            await restarted.DbAsync(async db =>
            {
                Assert.Equal(1, await db.NotificationOutbox.CountAsync(x => x.Status == "DeadLetter"));
                var pending = await db.NotificationOutbox.SingleAsync(x => x.Status == "Pending");
                Assert.Equal(clock.GetUtcNow().UtcDateTime.AddHours(1), pending.AvailableAtUtc);
                Assert.Equal(1, pending.AttemptCount);
            });
        }
    }
}
