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
    public async Task NotificationHttp_AuthenticationOwnershipPaginationAndPreferences()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file);
        foreach (var path in new[] { "/api/notifications", "/api/notifications/unread-count", "/api/notifications/preferences" })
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
        // Email delivery endpoints are gone entirely.
        using var gone = await host.Client.GetAsync("/api/admin/notification-delivery");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        foreach (var field in new[] { "status", "db", "utc", "lastSessionSyncUtc" })
        {
            var health = await host.Client.GetFromJsonAsync<JsonElement>("/api/health");
            Assert.True(health.TryGetProperty(field, out _));
        }
    }
}
