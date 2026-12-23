using System.Text.Json;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public class Round4NotificationTests
{
    [Fact]
    public async Task InAppNotification_EnqueuesEmailIntentInSameSave()
    {
        using var t = new TestDb();
        Mapping.Notify(t.Db, PatientUserId, "Booking", "Booking reference 123");
        await t.Db.SaveChangesAsync();

        var item = Assert.Single(t.Db.NotificationOutbox);
        Assert.Equal("InAppNotification", item.EventType);
        Assert.Equal("Pending", item.Status);
        Assert.Contains("Booking reference 123", item.PayloadJson);
    }

    [Fact]
    public async Task NotificationIntent_RollsBackWithBusinessTransaction()
    {
        using var t = new TestDb();
        await using (var tx = await t.Db.Database.BeginTransactionAsync())
        {
            Mapping.Notify(t.Db, PatientUserId, "Booking", "Temporary");
            await t.Db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        t.Db.ChangeTracker.Clear();
        Assert.Empty(t.Db.Notifications);
        Assert.Empty(t.Db.NotificationOutbox);
    }

    [Fact]
    public async Task ExplicitDeduplicationKey_AllowsOnlyOneIntent()
    {
        using var t = new TestDb();
        NotificationOutboxService.EnqueueEmail(t.Db, PatientUserId, "Payment", "generic_notification",
            new { title = "Paid", body = "Payment reference 4" }, deduplicationKey: "payment:4");
        NotificationOutboxService.EnqueueEmail(t.Db, PatientUserId, "Payment", "generic_notification",
            new { title = "Paid", body = "Payment reference 4" }, deduplicationKey: "payment:4");
        await t.Db.SaveChangesAsync();
        Assert.Single(t.Db.NotificationOutbox);
    }

    [Fact]
    public async Task PasswordResetOutbox_ContainsNoPlaintextToken()
    {
        using var t = new TestDb();
        var (status, body) = await Result(await Auth(t.Db).ForgotPassword(
            new ForgotPasswordDto { Email = "patient@ehgezly.local" }));
        Assert.Equal(200, status);
        var token = body!.Value.GetProperty("demo").GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        var payload = Assert.Single(t.Db.NotificationOutbox).PayloadJson;
        Assert.DoesNotContain(token, payload, StringComparison.Ordinal);
        Assert.DoesNotContain("password", payload, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("issuedAtUtc", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmailTemplate_EncodesDynamicValuesAndProvidesPlainText()
    {
        using var t = new TestDb();
        t.Db.NotificationOutbox.Add(new NotificationOutbox
        {
            RecipientUserID = PatientUserId,
            EventType = "Test",
            TemplateKey = "generic_notification",
            Language = "en",
            PayloadJson = JsonSerializer.Serialize(new { title = "<script>", body = "A & B" })
        });
        await t.Db.SaveChangesAsync();
        var item = Assert.Single(t.Db.NotificationOutbox);
        var rendered = await EmailTemplateRenderer.RenderAsync(t.Db, item,
            new PasswordResetService(Config()), new EmailOptions { PublicBaseUrl = "https://example.test" },
            CancellationToken.None);
        Assert.NotNull(rendered.Message);
        Assert.Contains("&lt;script&gt;", rendered.Message!.HtmlBody);
        Assert.Contains("A & B", rendered.Message.TextBody);
    }
}
