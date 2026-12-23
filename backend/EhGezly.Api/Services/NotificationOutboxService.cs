using System.Text.Json;
using EhGezly.Api.Data;
using EhGezly.Api.Models;

namespace EhGezly.Api.Services;

/// <summary>Creates durable notification intents in the caller's current transaction.
/// B-46: dedupe is scoped to the recipient, oversized payloads are truncated instead
/// of throwing inside the business transaction, and the unique index on
/// (RecipientUserID, DeduplicationKey) is the concurrency backstop — callers that
/// save must treat a unique violation on that index as "already enqueued".</summary>
public static class NotificationOutboxService
{
    public const int MaxPayloadLength = 4000;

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
            (db.NotificationOutbox.Local.Any(x =>
                 x.RecipientUserID == recipientUserId && x.DeduplicationKey == deduplicationKey) ||
             db.NotificationOutbox.Any(x =>
                 x.RecipientUserID == recipientUserId && x.DeduplicationKey == deduplicationKey)))
            return;

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (json.Length > MaxPayloadLength)
        {
            // Never roll back a booking/payment because a name/title was long:
            // keep a bounded, still-valid payload and let rendering fall back.
            json = JsonSerializer.Serialize(new
            {
                truncated = true,
                eventType,
                preview = json[..Math.Min(500, json.Length)]
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }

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
