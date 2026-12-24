using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>Stable action names written to AuditLogs. Filters and UI translate these.</summary>
public static class AuditActions
{
    public const string Login = "auth.login";
    public const string RateLimited = "auth.rate_limited";
    public const string PasswordResetRequested = "auth.password_reset_requested";
    public const string PasswordReset = "auth.password_reset";
    public const string PasswordResetLinkCreated = "auth.password_reset_link_created";

    public const string UserActivated = "user.activated";
    public const string UserDeactivated = "user.deactivated";
    public const string ReceptionistCreated = "receptionist.created";
    public const string ReceptionistActivated = "receptionist.activated";
    public const string ReceptionistDeactivated = "receptionist.deactivated";
    public const string DoctorCreated = "doctor.created";
    public const string DoctorApplicationSubmitted = "doctor.application_submitted";
    public const string DoctorApplicationApproved = "doctor.application_approved";
    public const string DoctorApplicationRejected = "doctor.application_rejected";
    public const string DoctorInviteCreated = "doctor.invite_created";
    public const string DoctorInviteUsed = "doctor.invite_used";
    public const string DoctorInviteRevoked = "doctor.invite_revoked";
    public const string DoctorActivated = "doctor.activated";
    public const string DoctorDeactivated = "doctor.deactivated";
    public const string AssignmentCreated = "assignment.created";
    public const string AssignmentActivated = "assignment.activated";
    public const string AssignmentDeactivated = "assignment.deactivated";
    public const string ReviewVisibilityChanged = "review.visibility_changed";
    public const string ClinicCreated = "clinic.created";
    public const string ClinicUpdated = "clinic.updated";
    public const string ClinicActivated = "clinic.activated";
    public const string ClinicDeactivated = "clinic.deactivated";
    public const string ClinicPhotoAdded = "clinic.photo_added";
    public const string ClinicPhotoDeleted = "clinic.photo_deleted";
    public const string ClinicPhotosReordered = "clinic.photos_reordered";
    public const string DoctorUpdated = "doctor.updated";
    public const string ReceptionistUpdated = "receptionist.updated";
    public const string AssignmentUpdated = "assignment.updated";
    public const string UserProfileUpdated = "user.profile_updated";
    public const string FamilyMemberUpdated = "patient.family_updated";
    public const string FamilyMemberDeleted = "patient.family_deleted";
    public const string FamilyMemberDeactivated = "patient.family_deactivated";
    public const string AppointmentAttendanceConfirmed = "appointment.attendance_confirmed";
    public const string AttendanceConfirmationPrompted = "appointment.attendance_prompted";
    public const string AppointmentAutoCancelled = "appointment.auto_cancelled";
    public const string AppointmentAutoNoShow = "appointment.auto_no_show";
    public const string NoShowStrikeRecorded = "no_show_strike.recorded";
    public const string NoShowStrikeRevoked = "no_show_strike.revoked";
    public const string SpecializationCreated = "specialization.created";
    public const string SessionCreated = "session.created";
    public const string SessionClosed = "session.closed";

    public const string AppointmentCreated = "appointment.created";
    public const string WalkInCreated = "appointment.walkin_created";
    public const string AppointmentCancelled = "appointment.cancelled";
    public const string AppointmentCheckedIn = "appointment.checked_in";
    public const string AppointmentInConsultation = "appointment.in_consultation";
    public const string AppointmentCompleted = "appointment.completed";
    public const string AppointmentNoShow = "appointment.no_show";
    public const string AppointmentRescheduled = "appointment.rescheduled";
    public const string AppointmentHoldExpired = "appointment.hold_expired";
    public const string QueueOpened = "queue.opened";
    public const string QueuePaused = "queue.paused";
    public const string QueueResumed = "queue.resumed";
    public const string QueueClosed = "queue.closed";
    public const string QueueTicketIssued = "queue.ticket_issued";
    public const string QueuePatientCalled = "queue.patient_called";
    public const string QueuePatientRecalled = "queue.patient_recalled";
    public const string QueuePatientSkipped = "queue.patient_skipped";
    public const string QueuePatientReturned = "queue.patient_returned";
    public const string QueuePatientNoShow = "queue.patient_no_show";
    public const string ConsultationStarted = "queue.consultation_started";
    public const string ConsultationCompleted = "queue.consultation_completed";
    public const string QueueDisplayPairingCreated = "queue.display_pairing_created";
    public const string QueueDisplayPaired = "queue.display_paired";
    public const string QueueDisplayRevoked = "queue.display_revoked";
    public const string ClinicalNoteCreated = "clinical_note.created";
    public const string ClinicalNoteUpdated = "clinical_note.updated";
    public const string ClinicalNoteFinalized = "clinical_note.finalized";
    public const string ClinicalNoteAddendumAdded = "clinical_note.addendum_added";
    public const string CareCaseCreated = "care_case.created";
    public const string CareCaseUpdated = "care_case.updated";
    public const string CareCaseClosed = "care_case.closed";
    public const string CareCaseReopened = "care_case.reopened";
    public const string CareCaseMilestoneCreated = "care_case.milestone_created";
    public const string CareCaseMilestoneChanged = "care_case.milestone_changed";
    public const string CareCaseLinked = "care_case.linked";
    public const string FollowUpCreated = "follow_up.created";
    public const string FollowUpChanged = "follow_up.changed";
    public const string FollowUpBooked = "follow_up.booked";
    public const string FollowUpFulfilled = "follow_up.fulfilled";
    public const string FollowUpReconciled = "follow_up.reconciled";
    public const string ClinicalChartViewed = "clinical_chart.viewed";

    public const string PaymentCashConfirmed = "payment.cash_confirmed";
    public const string PaymentOnlineSucceeded = "payment.online_succeeded";
    public const string PaymentRefundPartial = "payment.refund_partial";
    public const string PaymentRefundFull = "payment.refund_full";

    public const string ScheduleCreated = "schedule.created";
    public const string ScheduleUpdated = "schedule.updated";
    public const string ScheduleDeactivated = "schedule.deactivated";
    public const string ScheduleExceptionCreated = "schedule_exception.created";
    public const string ScheduleExceptionDeleted = "schedule_exception.deleted";
    public const string SessionsSynced = "sessions.synced";

    public const string ContactMessageRead = "contact_message.read";
    public const string PiiListViewed = "pii_list.viewed";
    public const string PaymentListViewed = "payment_list.viewed";
    public const string ReportExported = "report.exported";
    public const string AuditLogViewed = "audit_log.viewed";
    public const string PaymentCheckoutCreated = "payment.checkout_created";
    public const string PaymentRefundFailed = "payment.refund_failed";
    public const string PaymentReconciliationRequired = "payment.reconciliation_required";
    public const string PaymentReconciliationResolved = "payment.reconciliation_resolved";
    public const string QueueDisplayPairingFailed = "queue.display_pairing_failed";
    public const string HoldExpiryFailed = "background.hold_expiry_failed";
    public const string NoShowProtectionFailed = "background.no_show_protection_failed";
    public const string SessionSyncFailed = "background.session_sync_failed";
}

public static class AuditOutcomes
{
    public const string Success = "Success";
    public const string Failure = "Failure";
    public const string Denied = "Denied";
    public static readonly string[] All = { Success, Failure, Denied };
}

/// <summary>
/// Reusable append-only audit writer (Round 3 Task A).
/// - Actor identity (id + role) is derived ONLY from the authenticated claims principal
///   (or explicitly System for background sweeps, or a server-verified account for pre-login
///   auth flows). Callers never pass actor ids/roles as free parameters.
/// - Entries are added to the current DbContext (not saved) so critical mutations can commit
///   their audit row in the same transaction: a rollback leaves no success record and a failed
///   audit insert rolls the mutation back.
/// - Metadata is an explicit allowlist of keys with primitive/code-only values: no free text,
///   emails, tokens, hashes, passwords or payment credentials can be stored.
/// </summary>
public sealed class AuditService
{
    public int? ActorId => _actorUserId;
    public const string SystemRole = "System";
    public const string AnonymousRole = "Anonymous";

    private static readonly string[] RolePriority = { "PlatformAdmin", "Receptionist", "Doctor", "Patient" };

    // Explicit metadata allowlist. Adding a key here is a reviewed change; unknown keys throw so
    // callers cannot accidentally attach arbitrary (sensitive) data.
    private static readonly HashSet<string> AllowedMetaKeys = new(StringComparer.Ordinal)
    {
        "accountFound", "adopted", "added", "amount", "appointmentId", "clinicId", "date",
        "dayOfWeek", "doctorId", "endTime", "endpoint", "entityId", "errorCode", "exceptionId", "addendumId",
        "expiredCount", "isActive", "isAvailable", "isVisible", "job", "kept", "maxPatients",
        "method", "newAppointmentId", "newStatus", "paymentId", "paymentStatus", "previousStatus",
        "refundId", "refundType", "refundedAmount", "removed", "scheduleId", "sessionId",
        "slotDurationMinutes", "startTime", "targetRole", "targetUserId", "trigger", "updated", "ticketNumber",
        "careCaseId", "clinicalNoteId", "followUpId", "version", "count", "patientId",
        "milestoneId", "reopenCount", "previousPriority", "newPriority", "changedFields",
        "strikeId", "points", "specializationId", "requestedClinicId",
        "requestsNewClinic", "approvalStatus", "price", "durationMinutes",
        "inviteId", "boundToEmail", "expiresInDays", "regenerated",
        "photoId", "photoCount", "photoKind",
    };

    private static readonly Regex CodePattern = new("^[A-Za-z0-9_.:-]+$", RegexOptions.Compiled);

    private static readonly HashSet<string> StatusCodes = new(StringComparer.Ordinal)
    {
        "Active", "Inactive", "Visible", "Hidden", "Pending", "Confirmed", "PartiallyRefunded",
        "Paid", "Refunded", "Cancelled", "Failed", "CheckedIn", "InConsultation", "Completed",
        "NoShow", "Rescheduled", "Draft", "Finalized", "NeedsScheduling", "Scheduled", "Open", "Closed",
        "LateCancel", "AutoCancelUnconfirmed", "QueueNoShow", "AutoNoShow",
        "Monitoring", "NeedsFollowUp", "NeedsRescheduling", "MissedAppointment", "PendingApproval", "Approved", "Rejected",
    };

    // Keys whose values are fixed code vocabularies receive an exact-match allowlist on top of
    // the syntax check. Anything outside the set is rejected as free text.
    private static readonly Dictionary<string, HashSet<string>> AllowedCodeValues = new(StringComparer.Ordinal)
    {
        ["method"] = new(StringComparer.Ordinal) { "password", "demo", "Cash", "Online", "reset_token", "change_password", "admin_link", "reception_link" },
        ["trigger"] = new(StringComparer.Ordinal)
            { "payment_attempt", "manual", "manual_sync", "scheduled", "background_sweep", "hold_expiry", "pay_cash_expired", "no_show_protection" },
        ["job"] = new(StringComparer.Ordinal) { "hold_expiry_sweep", "session_sync", "no_show_protection_sweep" },
        ["endpoint"] = new(StringComparer.Ordinal) { "login", "password_reset_request", "reset_password", "auth", "register", "demo", "change_password" },
        ["targetRole"] = new(StringComparer.Ordinal)
            { "PlatformAdmin", "Receptionist", "Doctor", "Patient", "None" },
        ["refundType"] = new(StringComparer.Ordinal) { "Full", "Partial" },
        ["paymentStatus"] = new(StringComparer.Ordinal)
            { "Pending", "Paid", "PartiallyRefunded", "Refunded", "Cancelled", "Failed" },
        ["previousStatus"] = StatusCodes,
        ["newStatus"] = StatusCodes,
        ["previousPriority"] = new(StringComparer.Ordinal) { "Routine", "Watch", "PriorityFollowUp" },
        ["newPriority"] = new(StringComparer.Ordinal) { "Routine", "Watch", "PriorityFollowUp" },
        ["approvalStatus"] = new(StringComparer.Ordinal) { "PendingApproval", "Approved", "Rejected" },
        ["photoKind"] = new(StringComparer.Ordinal) { "Facade", "Entrance", "Landmark", "Street", "Other" },
    };

    private static readonly HashSet<string> AllowedErrorCodes = new(StringComparer.Ordinal)
        { "invalid_credentials", "invalid_or_expired_token", "rate_limited", "database_error", "job_error" };

    private static readonly Regex ActionPattern = new("^[a-z][a-z0-9_.]{1,63}$", RegexOptions.Compiled);
    private static readonly Regex EntityTypePattern = new("^[A-Za-z][A-Za-z0-9_]{1,39}$", RegexOptions.Compiled);

    private readonly AppDbContext _db;
    private readonly int? _actorUserId;
    private readonly string _actorRole;
    private readonly string _correlationId;
    private readonly string? _ipAddress;
    private readonly ILogger? _logger;
    private readonly TimeProvider? _clock;

    public AuditService(
        AppDbContext db,
        ClaimsPrincipal? user,
        string? correlationId = null,
        string? ipAddress = null,
        ILogger? logger = null,
        TimeProvider? clock = null)
    {
        _clock = clock;
        _db = db;
        _logger = logger;
        _actorUserId = TryUserId(user);
        _actorRole = DeriveRole(user);
        _correlationId = NormalizeCorrelation(correlationId);
        _ipAddress = System.Net.IPAddress.TryParse(ipAddress, out var parsedIp) ? parsedIp.ToString() : null;
    }

    /// <summary>Builds a service bound to the current HTTP request's claims / correlation id / IP.</summary>
    public static AuditService ForHttp(AppDbContext db, HttpContext? http, ILogger? logger = null) =>
        new(db, http?.User, http?.TraceIdentifier, http?.Connection?.RemoteIpAddress?.ToString(), logger);

    /// <summary>Records an action performed by the current authenticated actor (actor from claims).</summary>
    public AuditLog Record(string action, string entityType, string? entityId, string outcome,
        IReadOnlyDictionary<string, object?>? details = null) =>
        Add(action, entityType, entityId, outcome, details, _actorRole, _actorUserId);

    /// <summary>Records an entry for a server-verified account (login success, password reset for a known user).</summary>
    public AuditLog RecordUserAccount(int userId, IEnumerable<string> roles, string action,
        string entityType, string? entityId, string outcome, IReadOnlyDictionary<string, object?>? details = null) =>
        Add(action, entityType, entityId, outcome, details, JoinRoles(roles), userId);

    /// <summary>Records an unauthenticated/pre-auth action (login failure, unknown-account reset request).</summary>
    public AuditLog RecordAnonymous(string action, string entityType, string? entityId, string outcome,
        IReadOnlyDictionary<string, object?>? details = null) =>
        Add(action, entityType, entityId, outcome, details, AnonymousRole, null);

    /// <summary>Records a system actor entry (background jobs, scheduled sweeps).</summary>
    public AuditLog RecordSystem(string action, string entityType, string? entityId, string outcome,
        IReadOnlyDictionary<string, object?>? details = null) =>
        Add(action, entityType, entityId, outcome, details, SystemRole, null);

    private AuditLog Add(string action, string entityType, string? entityId, string outcome,
        IReadOnlyDictionary<string, object?>? details, string actorRole, int? actorUserId)
    {
        if (string.IsNullOrWhiteSpace(action) || action.Length > 80 || !ActionPattern.IsMatch(action))
            throw new ArgumentException($"Invalid audit action '{action}'.", nameof(action));
        if (string.IsNullOrWhiteSpace(entityType) || entityType.Length > 60 || !EntityTypePattern.IsMatch(entityType))
            throw new ArgumentException($"Invalid audit entity type '{entityType}'.", nameof(entityType));
        // B-47: entityId is an id, never a credential fragment (JWT segments match
        // the code pattern, so reject token-shaped values explicitly).
        if (entityId is not null && (entityId.Length == 0 || entityId.Length > 64 ||
            !CodePattern.IsMatch(entityId) ||
            entityId.Contains("eyJ", StringComparison.OrdinalIgnoreCase) ||
            entityId.Contains('@')))
            throw new ArgumentException("Invalid audit entity id.", nameof(entityId));
        if (Array.IndexOf(AuditOutcomes.All, outcome) < 0)
            throw new ArgumentException($"Invalid audit outcome '{outcome}'.", nameof(outcome));

        // IP address is only justified for credential/security events (auth.*), never for business mutations.
        var storeIp = action.StartsWith("auth.", StringComparison.Ordinal) ? _ipAddress : null;

        var entry = new AuditLog
        {
            OccurredAtUtc = (_clock ?? TimeProvider.System).GetUtcNow().UtcDateTime,
            ActorUserId = actorUserId,
            ActorRole = actorRole,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Outcome = outcome,
            CorrelationId = _correlationId,
            IpAddress = storeIp,
            DetailsJson = SerializeDetails(details),
        };
        _db.AuditLogs.Add(entry);
        return entry;
    }

    /// <summary>
    /// Saves a standalone non-critical entry (auth failure / rate-limit events) immediately.
    /// Caller must not have other pending changes. A failed write is never silent: it is logged
    /// as an error and reported through the false return value (critical mutations must instead
    /// add the entry to their own SaveChanges/transaction without this helper).
    /// </summary>
    public async Task<bool> TrySaveStandaloneAsync(AuditLog entry, CancellationToken ct = default)
    {
        try
        {
            // B-47: persist ONLY this entry. Any other pending change is detached
            // (callers must not rely on this helper to flush business mutations),
            // so a rolled-back mutation can never leave a ghost audit row behind.
            foreach (var pending in _db.ChangeTracker.Entries()
                         .Where(e => !ReferenceEquals(e.Entity, entry) &&
                                     e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                         .ToList())
                pending.State = EntityState.Detached;
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex)
        {
            _db.Entry(entry).State = EntityState.Detached;
            if (_logger is null) throw; // Never silently swallow a failed audit without a logger.
            _logger.LogError("Audit log write failed for action {Action} ({Outcome}, {ExceptionType}); the event was NOT recorded",
                entry.Action, entry.Outcome, ex.GetType().Name);
            return false;
        }
    }

    // ---------- actor derivation ----------
    private static int? TryUserId(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true) return null;
        return int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id > 0 ? id : null;
    }

    public static string DeriveRole(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true) return AnonymousRole;
        var roles = RolePriority.Where(r => user.IsInRole(r)).ToList();
        return roles.Count > 0 ? JoinRoles(roles) : "Authenticated";
    }

    private static string JoinRoles(IEnumerable<string> roles)
    {
        // B-47: only known role names are stored, never caller-supplied strings.
        var ordered = RolePriority.Where(r => roles.Contains(r)).ToList();
        var joined = ordered.Count == 0 ? AnonymousRole : string.Join(",", ordered);
        return joined.Length <= 64 ? joined : joined[..64];
    }

    private static string NormalizeCorrelation(string? raw)
    {
        var value = string.IsNullOrWhiteSpace(raw)
            ? Guid.NewGuid().ToString("N")
            : raw.Trim();
        value = Truncate(value, 64)!;
        return CodePattern.IsMatch(value) ? value : Guid.NewGuid().ToString("N");
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    // ---------- allowlisted metadata ----------
    private static string? SerializeDetails(IReadOnlyDictionary<string, object?>? details)
    {
        if (details is null || details.Count == 0) return null;
        var normalized = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in details)
        {
            if (!AllowedMetaKeys.Contains(key))
                throw new ArgumentException(
                    $"Audit metadata key '{key}' is not allowlisted. Add it to AuditService.AllowedMetaKeys only after review.");
            normalized[key] = value is null ? null : NormalizeValue(key, value);
        }
        var json = JsonSerializer.Serialize(normalized);
        if (json.Length > 2000)
            throw new ArgumentException("Audit metadata is too large (max 2000 chars).");
        return json;
    }

    private static readonly HashSet<string> ChangedFieldNames = new(StringComparer.Ordinal)
    {
        "none", "title", "label", "summary", "ongoingPlan", "priority", "status",
        "dueAtUtc", "instructions", "milestoneTitle", "targetAtUtc", "description", "targetDate", "linkedAppointmentId",
        "fullName", "phone", "name", "address", "email", "subtitle", "specializationId",
        "price", "durationMinutes", "maxPatientsPerDay", "relationshipType", "achievement",
        "practiceStartDate", "photoUrl", "clinicId", "coordinates", "photos",
    };

    private static object NormalizeValue(string key, object value)
    {
        // B-41: changed-field NAMES only, colon-joined, each from a fixed vocabulary.
        if (key == "changedFields")
        {
            if (value is not string fields || fields.Length > 200 ||
                fields.Split(':').Any(f => !ChangedFieldNames.Contains(f)))
                throw new ArgumentException(
                    "Audit metadata 'changedFields' must be colon-joined field names from the fixed vocabulary.");
            return fields;
        }
        if (AllowedCodeValues.ContainsKey(key) || key == "errorCode")
            return value is string code ? ValidateCode(key, code)
                : throw new ArgumentException($"Audit metadata '{key}' requires a reviewed code.");
        if (key is "accountFound" or "isActive" or "isAvailable" or "isVisible")
            return value is bool flag ? flag
                : throw new ArgumentException($"Audit metadata '{key}' requires a boolean.");
        if (key == "date" && value is DateOnly day) return day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (key is "startTime" or "endTime")
        {
            if (value is TimeOnly time) return time.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (value is string text && TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed)) return parsed.ToString("HH:mm");
            throw new ArgumentException($"Audit metadata '{key}' requires HH:mm.");
        }
        switch (value)
        {
            case bool b: return b;
            case int i: return i;
            case long l: return l;
            case byte by: return (int)by;
            case short s: return (int)s;
            case decimal m: return m;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d): return d;
            default:
                throw new ArgumentException(
                    $"Audit metadata '{key}' has unsupported type {value.GetType().Name}; only allowlisted primitives/codes are allowed.");
        }
    }

    private static string ValidateCode(string key, string text)
    {
        if (text.Length == 0 || text.Length > 64)
            throw new ArgumentException(
                $"Audit metadata '{key}' must be an allowlisted short code/enum/id, not free text or credentials.");

        // Fixed-vocabulary keys accept only their reviewed values.
        if (AllowedCodeValues.TryGetValue(key, out var allowed))
        {
            if (!allowed.Contains(text))
                throw new ArgumentException(
                    $"Audit metadata '{key}' value is not in the allowlisted vocabulary.");
            return text;
        }

        // Background failure codes: known classifications, or a bare exception type name
        // (e.g. SqliteException) produced by SanitizeErrorCode — never a message.
        if (key == "errorCode")
        {
            if (!AllowedErrorCodes.Contains(text))
                throw new ArgumentException("Audit metadata 'errorCode' must be an allowlisted code.");
            return text;
        }

        if (!CodePattern.IsMatch(text)
            || text.Contains("eyJ", StringComparison.OrdinalIgnoreCase)
            || text.Contains("bearer", StringComparison.OrdinalIgnoreCase)
            || text.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || text.Contains("password", StringComparison.OrdinalIgnoreCase)
            || text.Contains('@'))
            throw new ArgumentException(
                $"Audit metadata '{key}' must be an allowlisted short code/enum/id, not free text or credentials.");
        return text;
    }
}
