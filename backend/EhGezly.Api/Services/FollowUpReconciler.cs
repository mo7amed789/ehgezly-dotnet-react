using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>
/// Round 7B closed-loop follow-up reconciliation. When a linked appointment becomes Cancelled
/// or NoShow, the follow-up returns to the attention queue in the SAME transaction as the
/// appointment status change. Only IDs/status codes are written to audit metadata.
/// </summary>
public static class FollowUpReconciler
{
    public const string CancelledKind = "Cancelled";
    public const string NoShowKind = "NoShow";

    public static async Task ReconcileAppointmentAsync(AppDbContext db, int appointmentId, string kind,
        DateTime nowUtc, AuditService audit)
    {
        if (kind is not (CancelledKind or NoShowKind)) return;
        var linked = await db.CareFollowUps
            .Where(f => f.BookedAppointmentId == appointmentId && f.Status == FollowUpStates.Scheduled)
            .ToListAsync();
        if (linked.Count == 0) return;

        var nextStatus = kind == CancelledKind ? FollowUpStates.NeedsRescheduling : FollowUpStates.MissedAppointment;
        var eventType = kind == CancelledKind ? "AppointmentCancelled" : "AppointmentNoShow";
        foreach (var followUp in linked)
        {
            var previous = followUp.Status;
            followUp.LastMissedAppointmentId = appointmentId;
            followUp.LastMissedAtUtc = nowUtc;
            followUp.LastMissedKind = kind;
            followUp.BookedAppointmentId = null;
            followUp.Status = nextStatus;
            followUp.UpdatedAtUtc = nowUtc;
            db.CareFollowUpEvents.Add(new CareFollowUpEvent
            {
                CareFollowUpId = followUp.Id,
                EventType = eventType,
                FromStatus = previous,
                ToStatus = nextStatus,
                AppointmentId = appointmentId,
                // B-07: never 0 (FK); system events attribute to the follow-up creator.
                ActorUserId = audit.ActorId ?? followUp.CreatedByUserId,
                CreatedAtUtc = nowUtc
            });
            audit.Record(AuditActions.FollowUpReconciled, "CareFollowUp", followUp.Id.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["followUpId"] = followUp.Id,
                    ["appointmentId"] = appointmentId,
                    ["clinicId"] = followUp.ClinicId,
                    ["previousStatus"] = previous,
                    ["newStatus"] = nextStatus
                });
        }
    }

    /// <summary>B-06: rescheduling a follow-up's booked appointment relinks the
    /// follow-up to the replacement instead of orphaning it on a dead appointment.</summary>
    public static async Task RelinkRescheduledAsync(AppDbContext db, int oldAppointmentId,
        Appointment replacement, DateTime nowUtc, AuditService audit)
    {
        var linked = await db.CareFollowUps
            .Where(f => f.BookedAppointmentId == oldAppointmentId && f.Status == FollowUpStates.Scheduled)
            .ToListAsync();
        foreach (var followUp in linked)
        {
            followUp.RecommendedDueAtUtc ??= followUp.DueAtUtc;
            followUp.BookedAppointmentId = replacement.AppointmentID;
            followUp.DueAtUtc = CairoTime.ToUtc(replacement.AppointmentDate, replacement.AppointmentTime);
            followUp.UpdatedAtUtc = nowUtc;
            db.CareFollowUpEvents.Add(new CareFollowUpEvent
            {
                CareFollowUpId = followUp.Id,
                EventType = "AppointmentRescheduled",
                FromStatus = FollowUpStates.Scheduled,
                ToStatus = FollowUpStates.Scheduled,
                AppointmentId = replacement.AppointmentID,
                ActorUserId = audit.ActorId ?? followUp.CreatedByUserId,
                CreatedAtUtc = nowUtc
            });
            audit.Record(AuditActions.FollowUpReconciled, "CareFollowUp", followUp.Id.ToString(),
                AuditOutcomes.Success,
                new Dictionary<string, object?>
                {
                    ["followUpId"] = followUp.Id,
                    ["appointmentId"] = replacement.AppointmentID,
                    ["clinicId"] = followUp.ClinicId,
                    ["previousStatus"] = FollowUpStates.Scheduled,
                    ["newStatus"] = FollowUpStates.Scheduled
                });
        }
    }
}
