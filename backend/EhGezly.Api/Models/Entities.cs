namespace EhGezly.Api.Models;

// Entities mirror Eh Gezly Database Design Specification V2.1 (22 tables).
// Lookup tables keep the fixed IDs from the V2.1 seed (filtered indexes depend on them).
// DateTime columns are UTC instants (legacy names without the Utc suffix are kept to avoid
// column-rename migration churn; AppDbContext normalizes Kind on save). Decimal money columns
// are never ordered/compared in SQL (SQLite stores them as TEXT); minor-unit longs are used
// for settlement math.

public class Gender
{
    public int GenderID { get; set; }
    public string GenderName { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

public class Role
{
    public int RoleID { get; set; }
    public string RoleName { get; set; } = "";
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
}

public class Specialization
{
    public int SpecializationID { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class BookingStatus
{
    public int BookingStatusID { get; set; }
    public string StatusName { get; set; } = "";
    public string? Description { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public class PaymentMethod
{
    public int PaymentMethodID { get; set; }
    public string MethodName { get; set; } = "";
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
}

public class PaymentStatus
{
    public int PaymentStatusID { get; set; }
    public string StatusName { get; set; } = "";
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
}

public class User
{
    public int UserID { get; set; }
    public string FullName { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string? Address { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public int? GenderID { get; set; }
    public Gender? Gender { get; set; }
    public bool IsActive { get; set; } = true;
    public bool EmailConfirmed { get; set; }
    public DateTime? EmailVerificationIssuedAtUtc { get; set; }
    // Auth hardening (fix round): security stamp embedded in JWTs (sst claim) so password/role/
    // deactivation changes revoke outstanding tokens; lockout counters; normalized unique keys.
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
    public bool MustChangePassword { get; set; }
    public int FailedLoginCount { get; set; }
    public DateTime? LockoutEndUtc { get; set; }
    public string NormalizedEmail { get; set; } = "";
    public string NormalizedPhone { get; set; } = "";
    public bool PhoneConfirmed { get; set; }
    public DateTime? PasswordResetIssuedAtUtc { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    public List<UserRole> UserRoles { get; set; } = new();
}

public class UserRole
{
    public int UserID { get; set; }
    public User User { get; set; } = null!;
    public int RoleID { get; set; }
    public Role Role { get; set; } = null!;
    public DateTime AssignedAt { get; set; } = DateTime.UtcNow;
}

public class Doctor
{
    public int DoctorID { get; set; }
    public int UserID { get; set; }
    public User User { get; set; } = null!;
    public int SpecializationID { get; set; }
    public Specialization Specialization { get; set; } = null!;
    public string? Subtitle { get; set; }
    public string? Achievement { get; set; }
    public DateOnly? PracticeStartDate { get; set; }
    public string? PhotoUrl { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    public List<DoctorClinic> DoctorClinics { get; set; } = new();
}

public class Patient
{
    public int PatientID { get; set; }
    public int? OwnerUserID { get; set; } // null = walk-in (Phone then required)
    public User? OwnerUser { get; set; }
    public string FullName { get; set; } = "";
    public DateOnly? DateOfBirth { get; set; }
    public int? GenderID { get; set; }
    public Gender? Gender { get; set; }
    public string? RelationshipType { get; set; } // Self/Son/Daughter/Father/Mother/Spouse/Other
    public string? Phone { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class Receptionist
{
    public int ReceptionistID { get; set; }
    public int UserID { get; set; }
    public User User { get; set; } = null!;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    public List<ClinicReceptionist> ClinicReceptionists { get; set; } = new();
}

public class Clinic
{
    public int ClinicID { get; set; }
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class DoctorClinic
{
    public int DoctorID { get; set; }
    public Doctor Doctor { get; set; } = null!;
    public int ClinicID { get; set; }
    public Clinic Clinic { get; set; } = null!;
    public decimal ConsultationPrice { get; set; }
    public int ConsultationDurationMinutes { get; set; }
    public int? MaxPatientsPerDay { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class ClinicReceptionist
{
    public int ClinicID { get; set; }
    public Clinic Clinic { get; set; } = null!;
    public int ReceptionistID { get; set; }
    public Receptionist Receptionist { get; set; } = null!;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class DoctorSchedule
{
    public int ScheduleID { get; set; }
    public int DoctorID { get; set; }
    public int ClinicID { get; set; }
    public DoctorClinic DoctorClinic { get; set; } = null!;
    public byte DayOfWeek { get; set; } // 0=Sunday .. 6=Saturday (.NET convention)
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }
    public int SlotDurationMinutes { get; set; }
    public int? MaxPatients { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class DoctorScheduleException
{
    public int ExceptionID { get; set; }
    public int DoctorID { get; set; }
    public int ClinicID { get; set; }
    public DoctorClinic DoctorClinic { get; set; } = null!;
    public DateOnly ExceptionDate { get; set; }
    public TimeOnly? StartTime { get; set; }
    public TimeOnly? EndTime { get; set; }
    public bool IsAvailable { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class DoctorSession
{
    public int SessionID { get; set; }
    public int DoctorID { get; set; }
    public int ClinicID { get; set; }
    public DoctorClinic DoctorClinic { get; set; } = null!;
    public int? ScheduleID { get; set; }
    public DoctorSchedule? Schedule { get; set; }
    public DateOnly SessionDate { get; set; }
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }
    public int? MaxPatients { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>False when the generating schedule/exception no longer offers this session
    /// (kept for existing bookings/history, closed to new bookings).</summary>
    public bool IsBookable { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    public SessionQueue? Queue { get; set; }
}

public static class ClinicQueueStates
{
    public const string NotStarted = "NotStarted", Open = "Open", Paused = "Paused", Closed = "Closed";
    public const string Waiting = "Waiting", Called = "Called", InConsultation = "InConsultation";
    public const string Completed = "Completed", Skipped = "Skipped", NoShow = "NoShow", Cancelled = "Cancelled";
    public static readonly string[] Active = { Waiting, Called, InConsultation, Skipped };
}

public sealed class SessionQueue
{
    public int Id { get; set; }
    public int DoctorSessionId { get; set; }
    public DoctorSession DoctorSession { get; set; } = null!;
    public string Status { get; set; } = ClinicQueueStates.NotStarted;
    public int NextTicketNumber { get; set; } = 1;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? OpenedAtUtc { get; set; }
    public DateTime? PausedAtUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
    public string? DisplayRoomLabel { get; set; }
    public long Version { get; set; }
    public List<QueueEntry> Entries { get; set; } = new();
}

/// <summary>
/// Round 6E: purpose-specific waiting-room display authorization. A staff member creates a
/// short-lived single-use pairing code for one doctor session; exchanging it issues an opaque
/// display token stored only as a SHA-256 hash. The device row scopes the token to that
/// session and supports expiry and revocation. No user/patient credentials are reused.
/// </summary>
public sealed class QueueDisplayDevice
{
    public int Id { get; set; }
    public int DoctorSessionId { get; set; }
    public DoctorSession DoctorSession { get; set; } = null!;
    public string? Label { get; set; }
    public int? CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string PairingCodeHash { get; set; } = "";
    public DateTime PairingExpiresAtUtc { get; set; }
    public DateTime? PairingConsumedAtUtc { get; set; }
    public string? TokenHash { get; set; }
    public DateTime? TokenIssuedAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public DateTime? LastSeenAtUtc { get; set; }
}

public sealed class QueueEntry
{
    public int Id { get; set; }
    public int SessionQueueId { get; set; }
    public SessionQueue SessionQueue { get; set; } = null!;
    public int DoctorId { get; set; }
    public Doctor Doctor { get; set; } = null!;
    public int AppointmentId { get; set; }
    public Appointment Appointment { get; set; } = null!;
    public int TicketNumber { get; set; }
    public string Status { get; set; } = ClinicQueueStates.Waiting;
    public DateTime JoinedAtUtc { get; set; }
    public DateTime? CalledAtUtc { get; set; }
    public DateTime? ConsultationStartedAtUtc { get; set; }
    public DateTime? ConsultationCompletedAtUtc { get; set; }
    public DateTime? SkippedAtUtc { get; set; }
    public DateTime? LastRecalledAtUtc { get; set; }
    public int RecallCount { get; set; }
    public long Version { get; set; }
}

/// <summary>Longitudinal clinical care grouping, not a diagnosis.</summary>
public sealed class CareCase
{
    public int Id { get; set; }
    public int PatientId { get; set; }
    public Patient Patient { get; set; } = null!;
    public int ClinicId { get; set; }
    public Clinic Clinic { get; set; } = null!;
    public int DoctorId { get; set; }
    public Doctor Doctor { get; set; } = null!;
    public int? SourceAppointmentId { get; set; }
    public Appointment? SourceAppointment { get; set; }
    public int CreatedByUserId { get; set; }
    // Label is retained as the editable case title for Round 7A compatibility.
    public string Label { get; set; } = "";
    public string Priority { get; set; } = CareCasePriorities.Routine;
    public string Summary { get; set; } = "";
    public string OngoingPlan { get; set; } = "";
    public string Status { get; set; } = CareCaseStates.Open;
    public long Version { get; set; } = 1;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
    public string? ClosedOutcome { get; set; }
    public int ReopenCount { get; set; }
    public DateTime? LastReopenedAtUtc { get; set; }
    public List<CareCaseHistory> History { get; set; } = new();
    public List<CareCaseMilestone> Milestones { get; set; } = new();
    public List<CareCaseEncounterLink> EncounterLinks { get; set; } = new();
    public List<CareCaseNoteLink> NoteLinks { get; set; } = new();
}

public static class CareCaseStates
{
    public const string Open = "Open", Monitoring = "Monitoring", NeedsFollowUp = "NeedsFollowUp", Closed = "Closed";
    public static readonly string[] All = { Open, Monitoring, NeedsFollowUp, Closed };
    public static readonly string[] Active = { Open, Monitoring, NeedsFollowUp };
}

public static class CareCasePriorities
{
    public const string Routine = "Routine", Watch = "Watch", PriorityFollowUp = "PriorityFollowUp";
    public static readonly string[] All = { Routine, Watch, PriorityFollowUp };
}

/// <summary>Append-only case lifecycle/priority history. Outcome is shown only in the doctor thread.</summary>
public sealed class CareCaseHistory
{
    public int Id { get; set; }
    public int CareCaseId { get; set; }
    public CareCase CareCase { get; set; } = null!;
    public string EventType { get; set; } = "";
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    public string? FromPriority { get; set; }
    public string? ToPriority { get; set; }
    public string? Outcome { get; set; }
    public int ActorUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public static class MilestoneStates
{
    public const string Pending = "Pending", Completed = "Completed", Cancelled = "Cancelled";
    public static readonly string[] All = { Pending, Completed, Cancelled };
}

public sealed class CareCaseMilestone
{
    public int Id { get; set; }
    public int CareCaseId { get; set; }
    public CareCase CareCase { get; set; } = null!;
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public DateOnly TargetDate { get; set; }
    public string Status { get; set; } = MilestoneStates.Pending;
    public int? LinkedAppointmentId { get; set; }
    public Appointment? LinkedAppointment { get; set; }
    public int CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public int? CompletedByUserId { get; set; }
}

public sealed class CareCaseEncounterLink
{
    public int Id { get; set; }
    public int CareCaseId { get; set; }
    public CareCase CareCase { get; set; } = null!;
    public int AppointmentId { get; set; }
    public Appointment Appointment { get; set; } = null!;
    public int LinkedByUserId { get; set; }
    public DateTime LinkedAtUtc { get; set; }
}

/// <summary>
/// Round 7B note-to-case link. Finalized notes are immutable by database trigger, so linking an
/// existing note uses this append-only join table instead of updating the note row.
/// </summary>
public sealed class CareCaseNoteLink
{
    public int Id { get; set; }
    public int CareCaseId { get; set; }
    public CareCase CareCase { get; set; } = null!;
    public int ClinicalNoteId { get; set; }
    public ClinicalNote ClinicalNote { get; set; } = null!;
    public int LinkedByUserId { get; set; }
    public DateTime LinkedAtUtc { get; set; }
}

/// <summary>Drafts are versioned; finalized note content is immutable.</summary>
public sealed class ClinicalNote
{
    public int Id { get; set; }
    public int AppointmentId { get; set; }
    public Appointment Appointment { get; set; } = null!;
    public int? CareCaseId { get; set; }
    public CareCase? CareCase { get; set; }
    public int PatientId { get; set; }
    public Patient Patient { get; set; } = null!;
    public int ClinicId { get; set; }
    public Clinic Clinic { get; set; } = null!;
    public int DoctorId { get; set; }
    public Doctor Doctor { get; set; } = null!;
    public int AuthorUserId { get; set; }
    public string Body { get; set; } = "";
    public string Status { get; set; } = ClinicalNoteStates.Draft;
    public long Version { get; set; } = 1;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? FinalizedAtUtc { get; set; }
    public List<ClinicalNoteAddendum> Addenda { get; set; } = new();
}

public static class ClinicalNoteStates
{
    public const string Draft = "Draft", Finalized = "Finalized";
}

/// <summary>Append-only signed-off correction or continuation; not a rewrite of the note.</summary>
public sealed class ClinicalNoteAddendum
{
    public int Id { get; set; }
    public int ClinicalNoteId { get; set; }
    public ClinicalNote ClinicalNote { get; set; } = null!;
    public int AuthorUserId { get; set; }
    public string Body { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
}

public static class FollowUpStates
{
    public const string NeedsScheduling = "NeedsScheduling", Scheduled = "Scheduled";
    public const string NeedsRescheduling = "NeedsRescheduling", MissedAppointment = "MissedAppointment";
    public const string Completed = "Completed", Cancelled = "Cancelled";
    public static readonly string[] All =
        { NeedsScheduling, NeedsRescheduling, MissedAppointment, Scheduled, Completed, Cancelled };
    public static readonly string[] Active =
        { NeedsScheduling, NeedsRescheduling, MissedAppointment, Scheduled };
    public static readonly string[] Schedulable =
        { NeedsScheduling, NeedsRescheduling, MissedAppointment };
}

/// <summary>UTC due instant; a recommendation does not reserve a scheduling slot.</summary>
public sealed class CareFollowUp
{
    public int Id { get; set; }
    public int? CareCaseId { get; set; }
    public CareCase? CareCase { get; set; }
    public int PatientId { get; set; }
    public Patient Patient { get; set; } = null!;
    public int ClinicId { get; set; }
    public Clinic Clinic { get; set; } = null!;
    public int DoctorId { get; set; }
    public Doctor Doctor { get; set; } = null!;
    public int SourceAppointmentId { get; set; }
    public Appointment SourceAppointment { get; set; } = null!;
    public int? BookedAppointmentId { get; set; }
    public Appointment? BookedAppointment { get; set; }
    public int? LastMissedAppointmentId { get; set; }
    public Appointment? LastMissedAppointment { get; set; }
    public DateTime? LastMissedAtUtc { get; set; }
    public string? LastMissedKind { get; set; }
    public DateTime DueAtUtc { get; set; }
    public DateTime? RecommendedDueAtUtc { get; set; }
    public long Version { get; set; } = 1;
    public string Plan { get; set; } = "";
    public string Status { get; set; } = FollowUpStates.NeedsScheduling;
    public int CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public List<CareFollowUpEvent> Events { get; set; } = new();
}

public sealed class CareFollowUpEvent
{
    public int Id { get; set; }
    public int CareFollowUpId { get; set; }
    public CareFollowUp CareFollowUp { get; set; } = null!;
    public string EventType { get; set; } = "";
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    public int? AppointmentId { get; set; }
    public Appointment? Appointment { get; set; }
    public int ActorUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public class Appointment
{
    public int AppointmentID { get; set; }
    public int DoctorID { get; set; }
    public int ClinicID { get; set; }
    public DoctorClinic DoctorClinic { get; set; } = null!;
    public int PatientID { get; set; }
    public Patient Patient { get; set; } = null!;
    public int BookedByUserID { get; set; }
    public User BookedByUser { get; set; } = null!;
    public int BookingStatusID { get; set; }
    public BookingStatus BookingStatus { get; set; } = null!;
    public DateOnly AppointmentDate { get; set; }
    public TimeOnly AppointmentTime { get; set; }
    public int DurationMinutes { get; set; }      // snapshot at booking time
    public decimal ConsultationPrice { get; set; } // snapshot at booking time
    public int? QueueNumber { get; set; }          // per-session queue
    public int SessionID { get; set; }
    public DoctorSession Session { get; set; } = null!;
    public int? RescheduledFromAppointmentID { get; set; }
    public Appointment? RescheduledFromAppointment { get; set; }
    public DateTime? HoldExpiresAt { get; set; }   // pending online-payment hold
    public string? IdempotencyKey { get; set; }
    public long Version { get; set; } = 1;
    public string? VisitReason { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    public List<Payment> Payments { get; set; } = new();
    public AppointmentFinancialTerms? FinancialTerms { get; set; }
    public Review? Review { get; set; }
}

public class Payment
{
    public int PaymentID { get; set; }
    public string Purpose { get; set; } = PaymentModels.FullPayment;
    public int AppointmentID { get; set; }
    public Appointment Appointment { get; set; } = null!;
    public int PaymentMethodID { get; set; }
    public PaymentMethod PaymentMethod { get; set; } = null!;
    public int PaymentStatusID { get; set; }
    public PaymentStatus PaymentStatus { get; set; } = null!;
    public decimal Amount { get; set; }
    public decimal RefundedAmount { get; set; }
    public long Version { get; set; } = 1;
    public DateTime? PaidAt { get; set; }
    public string? TransactionReference { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    public List<PaymentRefund> Refunds { get; set; } = new();
}

/// <summary>One refund movement against a successful payment (partial refunds add up to RefundedAmount).</summary>
public class PaymentRefund
{
    public int RefundID { get; set; }
    public int PaymentID { get; set; }
    public Payment Payment { get; set; } = null!;
    public decimal Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public int? CreatedByUserID { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Messages submitted from the public "Contact us" page.</summary>
public class ContactMessage
{
    public int ContactMessageID { get; set; }
    public string FullName { get; set; } = "";
    public string Email { get; set; } = "";
    public string? Phone { get; set; }
    public string Subject { get; set; } = "";
    public string Message { get; set; } = "";
    public bool IsRead { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class Notification
{
    public int NotificationID { get; set; }
    public int UserID { get; set; }
    public User User { get; set; } = null!;
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public bool IsRead { get; set; }
    public DateTime? ReadAt { get; set; }
    public int? RelatedAppointmentID { get; set; }
    public Appointment? RelatedAppointment { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Durable intent to deliver a notification outside the business transaction. The payload is
/// deliberately small and sanitized; password reset rows contain only a user id and expiry, never
/// a plaintext reset token.
/// </summary>
public class NotificationOutbox
{
    public long Id { get; set; }
    public string EventType { get; set; } = "";
    public string Channel { get; set; } = "Email";
    public int? RecipientUserID { get; set; }
    public User? RecipientUser { get; set; }
    public string TemplateKey { get; set; } = "";
    public string Language { get; set; } = "ar";
    public string PayloadJson { get; set; } = "{}";
    public string? DeduplicationKey { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime AvailableAtUtc { get; set; } = DateTime.UtcNow;
    public int AttemptCount { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public string? LeaseId { get; set; }
    public DateTime? SentAtUtc { get; set; }
    public string? LastErrorCode { get; set; }
    public string? CorrelationId { get; set; }
}

/// <summary>Per-user optional notification settings. Missing rows use the documented defaults.</summary>
public class NotificationPreference
{
    public int UserID { get; set; }
    public User User { get; set; } = null!;
    public string PreferredLanguage { get; set; } = "ar";
    public bool EmailRemindersEnabled { get; set; } = true;
    public bool EmailUpdatesEnabled { get; set; } = true;
}

public class AppointmentStatusHistory
{
    public int HistoryID { get; set; }
    public int AppointmentID { get; set; }
    public Appointment Appointment { get; set; } = null!;
    public int BookingStatusID { get; set; }
    public BookingStatus BookingStatus { get; set; } = null!;
    public int? ChangedByUserID { get; set; }
    public User? ChangedByUser { get; set; }
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
    public string? Reason { get; set; }
}

public class Review
{
    public int ReviewID { get; set; }
    public int AppointmentID { get; set; }
    public Appointment Appointment { get; set; } = null!;
    public byte Rating { get; set; } // 1..5
    public string? Comment { get; set; }
    public bool IsVisible { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

/// <summary>
/// Append-only audit trail entry (Round 3 Task A). Deliberately has NO foreign key to Users so
/// history survives user deactivation/deletion; ActorUserId/ActorRole are snapshots written by
/// AuditService from the authenticated claims (or System for background work). DetailsJson holds
/// only allowlisted, sanitized metadata keys/values (never free text, secrets or tokens).
/// </summary>
public class AuditLog
{
    public long Id { get; set; }
    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;
    public int? ActorUserId { get; set; }
    public string ActorRole { get; set; } = "";
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string? EntityId { get; set; }
    public string Outcome { get; set; } = "";
    public string CorrelationId { get; set; } = "";
    public string? IpAddress { get; set; }
    public string? DetailsJson { get; set; }
}

/// Fixed lookup IDs from V2.1 seed.
public static class Lookup
{
    public const int RoleAdmin = 1, RoleDoctor = 2, RolePatient = 3, RoleReceptionist = 4;
    public const int Pending = 1, Confirmed = 2, CheckedIn = 3, InConsultation = 4,
                     Completed = 5, Cancelled = 6, NoShow = 7, Rescheduled = 8;
    public static readonly int[] Occupying = { Pending, Confirmed, CheckedIn, InConsultation };
    public const int PayPending = 1, PayPaid = 2, PayFailed = 3, PayCancelled = 4, PayRefunded = 5, PayPartial = 6;
    public const int MethodCash = 1, MethodCard = 2, MethodOnline = 3;

    public static string PaymentStatusName(int id) => id switch
    {
        PayPending => "Pending", PayPaid => "Paid", PayFailed => "Failed",
        PayCancelled => "Cancelled", PayRefunded => "Refunded", PayPartial => "PartiallyRefunded",
        _ => "Unknown"
    };

    public static string StatusName(int id) => id switch
    {
        Pending => "Pending", Confirmed => "Confirmed", CheckedIn => "CheckedIn",
        InConsultation => "InConsultation", Completed => "Completed",
        Cancelled => "Cancelled", NoShow => "NoShow", Rescheduled => "Rescheduled",
        _ => "Unknown"
    };
}
