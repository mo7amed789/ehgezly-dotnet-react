using System.Data;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

public sealed class QueueService(AppDbContext db, TimeProvider clock, IQueueUpdatePublisher? realtime = null,
    NoShowProtectionOptions? noShowOptions = null)
{
    private NoShowProtectionOptions Protection => noShowOptions ?? NoShowProtectionOptions.Default;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // Realtime broadcast is strictly post-commit and best-effort: the transport can be
    // slow, full or broken without affecting the committed database/HTTP operation.
    private void PublishAfterCommit(int sessionId)
    {
        try { realtime?.Publish(sessionId); }
        catch { /* isolated by contract; clients reconcile via REST snapshots */ }
    }

    public async Task<SessionQueue> GetOrCreateAsync(int sessionId, CancellationToken ct = default)
    {
        var session = await db.DoctorSessions.SingleOrDefaultAsync(x => x.SessionID == sessionId && x.IsActive &&
                x.DoctorClinic.IsActive && x.DoctorClinic.Doctor.IsActive && x.DoctorClinic.Clinic.IsActive, ct)
            ?? throw new ApiException(404, "session_not_found");
        var existing = await db.SessionQueues.Include(x => x.Entries)
            .SingleOrDefaultAsync(x => x.DoctorSessionId == sessionId, ct);
        if (existing is not null) return existing;
        var queue = new SessionQueue { DoctorSessionId = sessionId, CreatedAtUtc = Now };
        db.SessionQueues.Add(queue);
        try
        {
            await db.SaveChangesAsync(ct);
            return queue;
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex) || DbErrors.IsTransientConflict(ex))
        {
            // Two read-only callers (e.g. initial dashboard GETs) can race to create the
            // same session queue. The unique index decides; the loser adopts the winner.
            db.Entry(queue).State = EntityState.Detached;
            var winner = await db.SessionQueues.Include(x => x.Entries)
                .SingleOrDefaultAsync(x => x.DoctorSessionId == sessionId, ct);
            if (winner is null) throw;
            return winner;
        }
    }

    public async Task<SessionQueue> SetStateAsync(int sessionId, string action, AuditService audit, CancellationToken ct = default)
    {
        // SQLite: acquire the write lock before reading queue state so concurrent
        // callers serialize instead of racing on the same ticket/version rows.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            db.ChangeTracker.Clear(); // B-09: never decide on a stale tracked entity
            var queue = await GetOrCreateAsync(sessionId, ct);
            switch (action)
            {
                case "open":
                    if (queue.Status == ClinicQueueStates.Closed) throw new ApiException(409, "queue_closed");
                    // B-39: a queue opens only on its session day (Cairo).
                    var sessionDate = await db.DoctorSessions.Where(x => x.SessionID == sessionId)
                        .Select(x => x.SessionDate).SingleAsync(ct);
                    if (sessionDate != DateOnly.FromDateTime(CairoTime.FromUtc(Now)))
                        throw new ApiException(409, "queue_outside_session_day");
                    if (queue.Status == ClinicQueueStates.NotStarted) queue.OpenedAtUtc = Now;
                    queue.Status = ClinicQueueStates.Open;
                    break;
                case "pause":
                    if (queue.Status != ClinicQueueStates.Open) throw new ApiException(409, "queue_not_open");
                    queue.Status = ClinicQueueStates.Paused; queue.PausedAtUtc = Now;
                    break;
                case "resume":
                    if (queue.Status != ClinicQueueStates.Paused) throw new ApiException(409, "queue_not_paused");
                    queue.Status = ClinicQueueStates.Open; queue.PausedAtUtc = null;
                    break;
                case "close":
                    var unresolved = await db.QueueEntries.AnyAsync(x => x.SessionQueueId == queue.Id &&
                        (x.Status == ClinicQueueStates.Waiting || x.Status == ClinicQueueStates.Called || x.Status == ClinicQueueStates.InConsultation || x.Status == ClinicQueueStates.Skipped), ct);
                    if (unresolved) throw new ApiException(409, "queue_has_unresolved_entries");
                    queue.Status = ClinicQueueStates.Closed; queue.ClosedAtUtc = Now;
                    break;
                default: throw new ApiException(400, "invalid_queue_action");
            }
            queue.Version++;
            audit.Record(action switch { "open" => AuditActions.QueueOpened, "pause" => AuditActions.QueuePaused,
                "resume" => AuditActions.QueueResumed, _ => AuditActions.QueueClosed }, "SessionQueue", queue.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?> { ["sessionId"] = sessionId });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            PublishAfterCommit(sessionId);
            return queue;
        }
        catch (DbUpdateException ex) when (DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex)) { await tx.RollbackAsync(ct); throw new ApiException(409, "queue_concurrency_conflict"); }
    }

    public async Task<QueueEntry> CheckInAsync(int appointmentId, AuditService audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            db.ChangeTracker.Clear(); // B-09: never decide on a stale tracked entity
            var appointment = await db.Appointments.Include(x => x.Payments).Include(x => x.Patient)
                .SingleOrDefaultAsync(x => x.AppointmentID == appointmentId, ct)
                ?? throw new ApiException(404, "appointment_not_found");
            var existing = await db.QueueEntries.SingleOrDefaultAsync(x => x.AppointmentId == appointmentId, ct);
            if (existing is not null)
            {
                if (existing.Status is ClinicQueueStates.Cancelled or ClinicQueueStates.NoShow
                    or ClinicQueueStates.Completed)
                    throw new ApiException(409, "appointment_already_resolved");
                await tx.CommitAsync(ct);
                return existing;
            }
            if (appointment.BookingStatusID != Lookup.Confirmed) throw new ApiException(409, "appointment_not_checkin_eligible");
            if (appointment.AppointmentDate != CairoTime.Today) throw new ApiException(409, "checkin_outside_session_day");
            if (appointment.HoldExpiresAt is not null && appointment.HoldExpiresAt <= Now) throw new ApiException(409, "appointment_hold_expired");
            if (appointment.Payments.Any(x => x.PaymentStatusID == Lookup.PayPending)) throw new ApiException(409, "payment_pending");
            var queue = await GetOrCreateAsync(appointment.SessionID, ct);
            if (queue.Status == ClinicQueueStates.NotStarted)
            {
                queue.Status = ClinicQueueStates.Open; queue.OpenedAtUtc = Now;
            }
            if (queue.Status != ClinicQueueStates.Open) throw new ApiException(409, "queue_not_accepting_checkins");
            var number = queue.NextTicketNumber++;
            var entry = new QueueEntry { SessionQueueId = queue.Id, DoctorId = appointment.DoctorID,
                AppointmentId = appointmentId, TicketNumber = number, Status = ClinicQueueStates.Waiting,
                JoinedAtUtc = Now };
            db.QueueEntries.Add(entry);
            appointment.BookingStatusID = Lookup.CheckedIn; appointment.UpdatedAt = Now;
            Mapping.History(db, appointment.AppointmentID, Lookup.CheckedIn, audit.ActorId, "Queue check-in");
            queue.Version++;
            audit.Record(AuditActions.QueueTicketIssued, "QueueEntry", appointmentId.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?> { ["sessionId"] = appointment.SessionID, ["ticketNumber"] = number });
            audit.Record(AuditActions.AppointmentCheckedIn, "Appointment", appointmentId.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?> { ["appointmentId"] = appointmentId, ["previousStatus"] = "Confirmed", ["newStatus"] = "CheckedIn" });
            Mapping.Notify(db, appointment.Patient.OwnerUserID, "تم تسجيل حضورك", $"رقم دورك {number}.", appointmentId);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            PublishAfterCommit(queue.DoctorSessionId);
            return entry;
        }
        catch (ApiException) { await tx.RollbackAsync(ct); throw; }
        catch (DbUpdateException ex) when (DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex)) { await tx.RollbackAsync(ct); throw new ApiException(409, "queue_concurrency_conflict"); }
    }

    public async Task<QueueEntry> TransitionAsync(int entryId, string action, AuditService audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            db.ChangeTracker.Clear(); // B-09: never decide on a stale tracked entity
            var entry = await db.QueueEntries.Include(x => x.SessionQueue).ThenInclude(x => x.DoctorSession)
                .Include(x => x.Appointment).ThenInclude(x => x.Patient)
                .SingleOrDefaultAsync(x => x.Id == entryId, ct)
                ?? throw new ApiException(404, "queue_entry_not_found");
            var queue = entry.SessionQueue;
            var appointment = entry.Appointment;
            var now = Now;
            var previousAppointmentStatus = Lookup.StatusName(appointment.BookingStatusID);
            switch (action)
            {
                case "call-next":
                    // B-39: divergent branch removed; CallNextAsync is the only path.
                    throw new ApiException(400, "invalid_queue_transition");
                case "recall":
                    if (entry.Status != ClinicQueueStates.Called) throw new ApiException(409, "entry_not_called");
                    if (entry.RecallCount >= 5) throw new ApiException(409, "recall_limit_reached");
                    if (entry.LastRecalledAtUtc is { } lastRecall && now - lastRecall < TimeSpan.FromSeconds(30))
                        throw new ApiException(409, "recall_cooldown");
                    entry.RecallCount++; entry.LastRecalledAtUtc = now;
                    audit.Record(AuditActions.QueuePatientRecalled, "QueueEntry", entry.Id.ToString(), AuditOutcomes.Success);
                    break;
                case "start":
                    if (entry.Status != ClinicQueueStates.Called || queue.Status != ClinicQueueStates.Open) throw new ApiException(409, "entry_not_startable");
                    if (appointment.BookingStatusID != Lookup.CheckedIn) throw new ApiException(409, "appointment_state_conflict");
                    if (await db.QueueEntries.AnyAsync(x => x.DoctorId == entry.DoctorId && x.Status == ClinicQueueStates.InConsultation, ct))
                        throw new ApiException(409, "doctor_consultation_active");
                    entry.Status = ClinicQueueStates.InConsultation; entry.ConsultationStartedAtUtc = now;
                    appointment.BookingStatusID = Lookup.InConsultation; appointment.UpdatedAt = now;
                    Mapping.History(db, appointment.AppointmentID, Lookup.InConsultation, audit.ActorId, null);
                    Mapping.Notify(db, appointment.Patient.OwnerUserID, "تحديث الحجز",
                        $"حجزك رقم {appointment.AppointmentID}: InConsultation.", appointment.AppointmentID);
                    audit.Record(AuditActions.AppointmentInConsultation, "Appointment", appointment.AppointmentID.ToString(), AuditOutcomes.Success,
                        new Dictionary<string, object?> { ["appointmentId"] = appointment.AppointmentID,
                            ["previousStatus"] = previousAppointmentStatus, ["newStatus"] = "InConsultation" });
                    audit.Record(AuditActions.ConsultationStarted, "QueueEntry", entry.Id.ToString(), AuditOutcomes.Success);
                    break;
                case "complete":
                    if (entry.Status != ClinicQueueStates.InConsultation) throw new ApiException(409, "entry_not_in_consultation");
                    if (appointment.BookingStatusID != Lookup.InConsultation) throw new ApiException(409, "appointment_state_conflict");
                    entry.Status = ClinicQueueStates.Completed; entry.ConsultationCompletedAtUtc = now;
                    appointment.BookingStatusID = Lookup.Completed; appointment.UpdatedAt = now;
                    Mapping.History(db, appointment.AppointmentID, Lookup.Completed, audit.ActorId, null);
                    Mapping.Notify(db, appointment.Patient.OwnerUserID, "تحديث الحجز",
                        $"حجزك رقم {appointment.AppointmentID}: Completed.", appointment.AppointmentID);
                    audit.Record(AuditActions.AppointmentCompleted, "Appointment", appointment.AppointmentID.ToString(), AuditOutcomes.Success,
                        new Dictionary<string, object?> { ["appointmentId"] = appointment.AppointmentID,
                            ["previousStatus"] = previousAppointmentStatus, ["newStatus"] = "Completed" });
                    audit.Record(AuditActions.ConsultationCompleted, "QueueEntry", entry.Id.ToString(), AuditOutcomes.Success);
                    break;
                case "skip":
                    if (entry.Status != ClinicQueueStates.Called) throw new ApiException(409, "entry_not_called");
                    entry.Status = ClinicQueueStates.Skipped; entry.SkippedAtUtc = now;
                    audit.Record(AuditActions.QueuePatientSkipped, "QueueEntry", entry.Id.ToString(), AuditOutcomes.Success);
                    break;
                case "return":
                    if (entry.Status != ClinicQueueStates.Skipped) throw new ApiException(409, "entry_not_skipped");
                    // B-39: rejoin at the back; original ticket kept for display only.
                    entry.Status = ClinicQueueStates.Waiting;
                    entry.JoinedAtUtc = now; entry.SkippedAtUtc = null; entry.CalledAtUtc = null;
                    audit.Record(AuditActions.QueuePatientReturned, "QueueEntry", entry.Id.ToString(), AuditOutcomes.Success);
                    break;
                case "no-show":
                    if (entry.Status is not (ClinicQueueStates.Called or ClinicQueueStates.Waiting or ClinicQueueStates.Skipped))
                        throw new ApiException(409, "entry_not_no_show_eligible");
                    if (appointment.BookingStatusID is Lookup.Cancelled or Lookup.Completed or Lookup.Rescheduled)
                        throw new ApiException(409, "appointment_state_conflict");
                    entry.Status = ClinicQueueStates.NoShow; appointment.BookingStatusID = Lookup.NoShow; appointment.UpdatedAt = now;
                    Mapping.History(db, appointment.AppointmentID, Lookup.NoShow, audit.ActorId, null);
                    await NoShowProtection.RecordStrikeAsync(db, Protection, appointment,
                        NoShowStrikeKinds.QueueNoShow, NoShowProtection.NoShowPoints, now, audit);
                    await FollowUpReconciler.ReconcileAppointmentAsync(db, appointment.AppointmentID,
                        FollowUpReconciler.NoShowKind, now, audit);
                    Mapping.Notify(db, appointment.Patient.OwnerUserID, "تحديث الحجز",
                        $"حجزك رقم {appointment.AppointmentID}: NoShow.", appointment.AppointmentID);
                    audit.Record(AuditActions.AppointmentNoShow, "Appointment", appointment.AppointmentID.ToString(), AuditOutcomes.Success,
                        new Dictionary<string, object?> { ["appointmentId"] = appointment.AppointmentID,
                            ["previousStatus"] = previousAppointmentStatus, ["newStatus"] = "NoShow" });
                    audit.Record(AuditActions.QueuePatientNoShow, "QueueEntry", entry.Id.ToString(), AuditOutcomes.Success);
                    break;
                default: throw new ApiException(400, "invalid_queue_transition");
            }
            entry.Version++; queue.Version++;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            PublishAfterCommit(queue.DoctorSessionId);
            return entry;
        }
        catch (ApiException) { await tx.RollbackAsync(ct); throw; }
        catch (DbUpdateException ex) when (DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex)) { await tx.RollbackAsync(ct); throw new ApiException(409, "queue_concurrency_conflict"); }
    }

    public async Task<QueueEntry> CallNextAsync(int sessionId, AuditService audit, int? expectedAppointmentId = null,
        CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            db.ChangeTracker.Clear(); // B-09: never decide on a stale tracked entity
            var queue = await db.SessionQueues.SingleOrDefaultAsync(x => x.DoctorSessionId == sessionId, ct)
                ?? throw new ApiException(404, "queue_not_found");
            if (queue.Status != ClinicQueueStates.Open) throw new ApiException(409, "queue_not_open");
            var session = await db.DoctorSessions.SingleAsync(x => x.SessionID == sessionId, ct);
            if (await db.QueueEntries.AnyAsync(x => x.DoctorId == session.DoctorID && x.Status == ClinicQueueStates.InConsultation, ct))
                throw new ApiException(409, "doctor_consultation_active");
            var currentCalled = await db.QueueEntries.Where(x => x.SessionQueueId == queue.Id && x.Status == ClinicQueueStates.Called)
                .OrderBy(x => x.CalledAtUtc).ThenBy(x => x.TicketNumber).FirstOrDefaultAsync(ct);
            if (currentCalled is not null)
            {
                if (expectedAppointmentId is not null && currentCalled.AppointmentId != expectedAppointmentId)
                    throw new ApiException(409, "appointment_not_next_in_queue");
                await tx.CommitAsync(ct);
                return currentCalled;
            }
            var next = await db.QueueEntries.Include(x => x.Appointment).ThenInclude(x => x.Patient)
                .Where(x => x.SessionQueueId == queue.Id && x.Status == ClinicQueueStates.Waiting)
                .OrderBy(x => x.Appointment.AppointmentTime).ThenBy(x => x.JoinedAtUtc).ThenBy(x => x.TicketNumber)
                .FirstOrDefaultAsync(ct) ?? throw new ApiException(409, "queue_empty");
            if (expectedAppointmentId is not null && next.AppointmentId != expectedAppointmentId)
                throw new ApiException(409, "appointment_not_next_in_queue");
            next.Status = ClinicQueueStates.Called; next.CalledAtUtc = Now; next.Version++;
            queue.Version++;
            audit.Record(AuditActions.QueuePatientCalled, "QueueEntry", next.Id.ToString(), AuditOutcomes.Success,
                new Dictionary<string, object?> { ["sessionId"] = sessionId, ["ticketNumber"] = next.TicketNumber });
            Mapping.Notify(db, next.Appointment.Patient.OwnerUserID, "حان دورك", $"يرجى التوجه للطبيب. رقم دورك {next.TicketNumber}.", next.AppointmentId);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            PublishAfterCommit(sessionId);
            return next;
        }
        catch (ApiException) { await tx.RollbackAsync(ct); throw; }
        catch (DbUpdateException ex) when (DbErrors.IsTransientConflict(ex) || DbErrors.IsUniqueViolation(ex)) { await tx.RollbackAsync(ct); throw new ApiException(409, "queue_concurrency_conflict"); }
    }

    public async Task<object> SnapshotAsync(int sessionId, int? appointmentId = null, CancellationToken ct = default)
    {
        var queue = await db.SessionQueues.Include(x => x.DoctorSession)
            .SingleOrDefaultAsync(x => x.DoctorSessionId == sessionId, ct)
            ?? throw new ApiException(404, "queue_not_found");
        var entries = await db.QueueEntries.Include(x => x.Appointment).ThenInclude(x => x.Patient)
            .Where(x => x.SessionQueueId == queue.Id).ToListAsync(ct);
        var current = entries.FirstOrDefault(x => x.Status == ClinicQueueStates.InConsultation)
            ?? entries.FirstOrDefault(x => x.Status == ClinicQueueStates.Called);
        var own = appointmentId is null ? null : entries.FirstOrDefault(x => x.AppointmentId == appointmentId);
        var waiting = entries.Where(x => x.Status == ClinicQueueStates.Waiting)
            .OrderBy(x => x.Appointment.AppointmentTime).ThenBy(x => x.JoinedAtUtc).ThenBy(x => x.TicketNumber).ToList();
        var ownIndex = own is null ? -1 : waiting.FindIndex(x => x.Id == own.Id);
        return new { queue.Id, queue.DoctorSessionId, queue.Status, queue.Version,
            queueVersion = queue.Version, queue.NextTicketNumber,
            currentTicketNumber = current?.TicketNumber,
            entries = entries.OrderBy(x => x.TicketNumber).Select(x => new { x.Id, x.TicketNumber, x.Status,
                appointmentId = x.AppointmentId, patientName = x.Appointment.Patient.FullName, x.JoinedAtUtc }),
            own = own is null ? null : new { own.TicketNumber, own.Status,
                patientsAhead = ownIndex < 0 ? 0 : ownIndex,
                currentTicketNumber = current?.TicketNumber } };
    }
}
