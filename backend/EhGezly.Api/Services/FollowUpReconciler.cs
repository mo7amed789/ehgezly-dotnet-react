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
                ActorUserId = audit.ActorId ?? 0,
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
}
