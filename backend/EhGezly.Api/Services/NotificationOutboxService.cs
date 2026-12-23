using System.Text.Json;
using EhGezly.Api.Data;
using EhGezly.Api.Models;

namespace EhGezly.Api.Services;

/// <summary>Creates durable notification intents in the caller's current transaction.</summary>
public static class NotificationOutboxService
{
    public static void EnqueueEmail(
        AppDbContext db,
        int? recipientUserId,
        string eventType,
        string templateKey,
        object payload,
        string language = "ar",
        string? deduplicationKey = null,
        DateTime? availableAtUtc = null,
        string? correlationId = null)
    {
        if (recipientUserId is null) return;

        if (deduplicationKey is not null &&
            (db.NotificationOutbox.Local.Any(x => x.DeduplicationKey == deduplicationKey) ||
             db.NotificationOutbox.Any(x => x.DeduplicationKey == deduplicationKey)))
            return;

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (json.Length > 4000)
            throw new InvalidOperationException("Notification payload exceeds the permitted size.");

        db.NotificationOutbox.Add(new NotificationOutbox
        {
            RecipientUserID = recipientUserId,
            EventType = eventType,
            Channel = "Email",
            TemplateKey = templateKey,
            Language = language is "en" ? "en" : "ar",
            PayloadJson = json,
            DeduplicationKey = deduplicationKey,
            AvailableAtUtc = availableAtUtc ?? DateTime.UtcNow,
            CorrelationId = correlationId
        });
    }
}
