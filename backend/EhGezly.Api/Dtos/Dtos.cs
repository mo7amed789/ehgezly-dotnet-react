using System.ComponentModel.DataAnnotations;

namespace EhGezly.Api.Dtos;

public class RegisterDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string FullName { get; set; } = "";
    [Required, EmailAddress, StringLength(254)] public string Email { get; set; } = "";
    [Required, StringLength(32, MinimumLength = 7)] public string Phone { get; set; } = "";
    [Required, StringLength(256, MinimumLength = 12)] public string Password { get; set; } = "";
}

public class LoginDto
{
    [Required, EmailAddress, StringLength(254)] public string Email { get; set; } = "";
    [Required, StringLength(256)] public string Password { get; set; } = "";
}

public class ChangePasswordDto
{
    [Required, StringLength(256)] public string CurrentPassword { get; set; } = "";
    [Required, StringLength(256, MinimumLength = 12)] public string NewPassword { get; set; } = "";
}

public class DemoLoginDto
{
    [Required, StringLength(32)] public string Role { get; set; } = "";
}

public class FamilyMemberDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string FullName { get; set; } = "";
    // Son | Daughter | Father | Mother | Spouse | Brother | Sister (never Self: that is /api/me)
    [Required, StringLength(20)] public string RelationshipType { get; set; } = "";
    [StringLength(32)] public string? Phone { get; set; }
}

/// PUT /api/me: profile fields only. Email and roles are never changed through this DTO;
/// unknown/extra JSON fields (email, roles, ...) are ignored by model binding.
public class UpdateMeDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string FullName { get; set; } = "";
    [Required, StringLength(32, MinimumLength = 7)] public string Phone { get; set; } = "";
}

public class RevokeStrikeDto
{
    [Required, StringLength(300, MinimumLength = 3)] public string Reason { get; set; } = "";
}

public class BookDto
{
    [Required] public int SessionID { get; set; }
    [Range(0, 1439)] public int StartMinutes { get; set; }
    public int? PatientID { get; set; }              // patient booking for self/family
    [StringLength(150)] public string? WalkInName { get; set; }   // receptionist walk-in
    [StringLength(32)] public string? WalkInPhone { get; set; }
    [StringLength(500)] public string? VisitReason { get; set; }
    /// "Cash" (default, confirmed at clinic) or "Online" (Pending + 15-minute hold)
    [StringLength(20)] public string? PaymentMethod { get; set; }
    [StringLength(100, MinimumLength = 8)] public string? IdempotencyKey { get; set; }
}

public class RefundDto
{
    [Range(0.01, 1000000)] public decimal Amount { get; set; }
    // B-12: required; enforced again in the controller/service (400 when missing).
    [StringLength(100, MinimumLength = 8)] public string? IdempotencyKey { get; set; }
    [StringLength(300)] public string? Reason { get; set; }
}

public class PayOnlineDto
{
    [StringLength(100, MinimumLength = 8)] public string? IdempotencyKey { get; set; }
}

/// N-05: admin reconciliation resolution. Reason is operator context only; it is
/// length-bounded and never written to audit metadata (allowlist is code-only).
public class ResolveReconciliationDto
{
    [StringLength(300)] public string? Reason { get; set; }
}

public class ContactDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string FullName { get; set; } = "";
    [Required, EmailAddress, StringLength(254)] public string Email { get; set; } = "";
    [StringLength(32)] public string? Phone { get; set; }
    [Required, StringLength(150, MinimumLength = 2)] public string Subject { get; set; } = "";
    [Required, StringLength(2000, MinimumLength = 5)] public string Message { get; set; } = "";
}

public class ScheduleDto
{
    [Required] public int DoctorID { get; set; }
    [Required] public int ClinicID { get; set; }
    [Range(0, 6)] public int DayOfWeek { get; set; }
    [Required, StringLength(5)] public string StartTime { get; set; } = "";   // HH:mm
    [Required, StringLength(5)] public string EndTime { get; set; } = "";     // HH:mm
    [Range(5, 240)] public int SlotDurationMinutes { get; set; } = 30;
    [Range(1, 500)] public int? MaxPatients { get; set; }
    public bool? IsActive { get; set; }
}

public class ScheduleExceptionDto
{
    [Required] public int DoctorID { get; set; }
    [Required] public int ClinicID { get; set; }
    [Required, StringLength(10, MinimumLength = 10)] public string Date { get; set; } = "";        // yyyy-MM-dd
    [StringLength(5)] public string? StartTime { get; set; }                   // HH:mm (optional for a day off)
    [StringLength(5)] public string? EndTime { get; set; }
    public bool IsAvailable { get; set; } = false;           // false = vacation/block, true = extra shift
    [StringLength(300)] public string? Reason { get; set; }
}

public class ReceptionistDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string FullName { get; set; } = "";
    [Required, EmailAddress, StringLength(254)] public string Email { get; set; } = "";
    [Required, StringLength(32, MinimumLength = 7)] public string Phone { get; set; } = "";
    [Required, StringLength(256, MinimumLength = 12)] public string? Password { get; set; }
    [Required] public int ClinicID { get; set; }
}

public class ActiveDto
{
    public bool IsActive { get; set; }
}

public class ReviewVisibilityDto
{
    public bool IsVisible { get; set; }
}

/// Public "forgot password" request. Always answered with the same generic
/// 200; when the account exists the admins get an in-app notification and
/// hand over a manual reset link. Nothing is emailed.
public class PasswordResetRequestDto
{
    [Required, EmailAddress, StringLength(254)] public string Email { get; set; } = "";
}

public class ResetPasswordDto
{
    [Required, StringLength(512)] public string Token { get; set; } = "";
    [Required, StringLength(256, MinimumLength = 12)] public string NewPassword { get; set; } = "";
}

public class NotificationPreferenceDto
{
    [Required, StringLength(5)] public string PreferredLanguage { get; set; } = "ar";
}

public class StatusDto
{
    [Required, StringLength(32)] public string Status { get; set; } = "";
    [StringLength(300)] public string? Reason { get; set; }
}

public class ReviewDto
{
    [Range(1, 5)] public int Rating { get; set; }
    [StringLength(1000)] public string? Comment { get; set; }
}

public class RescheduleDto
{
    [Required] public int SessionID { get; set; }
    [Range(0, 1439)] public int StartMinutes { get; set; }
}

public class ClinicDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string Name { get; set; } = "";
    [Required, StringLength(500, MinimumLength = 3)] public string Address { get; set; } = "";
    [StringLength(32)] public string? Phone { get; set; }
    [Required, EmailAddress, StringLength(254)] public string Email { get; set; } = "";
    // Optional map pin: latitude+longitude together or neither (null clears).
    // Range/pairing is validated in the controller -> 400 invalid_coordinates.
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    // Optional location photos, saved atomically with the clinic. On create:
    // inserted with it. On edit: null = leave photos unchanged, a list
    // (possibly empty) replaces the whole set. Max 8; any invalid photo
    // rejects the whole request before anything is written.
    [MaxLength(8)] public List<ClinicPhotoDto>? Photos { get; set; }
}

/// PUT /api/admin/doctors/{id}: same shape as creation minus identity fields (email/password
/// are not editable here) and minus the clinic assignment (separate assignment endpoint).
/// Fields are nullable so a partial PUT applies only what was sent.
public class UpdateDoctorDto
{
    [StringLength(150, MinimumLength = 2)] public string? FullName { get; set; }
    [StringLength(32, MinimumLength = 7)] public string? Phone { get; set; }
    public int? SpecializationID { get; set; }
    [StringLength(200)] public string? Subtitle { get; set; }
    [StringLength(500)] public string? Achievement { get; set; }
    [StringLength(10)] public string? PracticeStartDate { get; set; } // yyyy-MM-dd
    [StringLength(1000)] public string? PhotoUrl { get; set; }
}

/// PUT /api/admin/receptionists/{id}: identity fields (email/password) are not editable;
/// ClinicID, when sent, moves the receptionist to that single clinic.
public class UpdateReceptionistDto
{
    [StringLength(150, MinimumLength = 2)] public string? FullName { get; set; }
    [StringLength(32, MinimumLength = 7)] public string? Phone { get; set; }
    public int? ClinicID { get; set; }
}

/// PUT /api/admin/assignments/{doctorId}/{clinicId}: price/duration apply when sent;
/// MaxPatientsPerDay is the full value (null clears the daily cap).
public class UpdateAssignmentDto
{
    [Range(0, 100000)] public decimal? Price { get; set; }
    [Range(5, 240)] public int? DurationMinutes { get; set; }
    [Range(1, 500)] public int? MaxPatientsPerDay { get; set; }
}

public class SpecializationDto
{
    [Required, StringLength(100, MinimumLength = 2)] public string Name { get; set; } = "";
}

public class DoctorDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string FullName { get; set; } = "";
    [Required, EmailAddress, StringLength(254)] public string Email { get; set; } = "";
    [Required, StringLength(32, MinimumLength = 7)] public string Phone { get; set; } = "";
    [Required, StringLength(256, MinimumLength = 12)] public string? Password { get; set; }
    [Required] public int SpecializationID { get; set; }
    [StringLength(200)] public string? Subtitle { get; set; }
    // Optional doctor photo: public https URL only (shape-checked, never
    // fetched). Empty/null = no photo (frontend shows initials avatar).
    [StringLength(1000)] public string? PhotoUrl { get; set; }
    [Required] public int ClinicID { get; set; }
    [Range(0, 100000)] public decimal Price { get; set; }
    [Range(5, 240)] public int DurationMinutes { get; set; } = 30;
}

public class AssignmentDto
{
    [Required] public int DoctorID { get; set; }
    [Required] public int ClinicID { get; set; }
    [Range(0, 100000)] public decimal Price { get; set; }
    [Range(5, 240)] public int DurationMinutes { get; set; } = 30;
}

/// Public doctor self-signup. Clinic fields are OPTIONAL information/shortcut:
/// ClinicID (existing) or NewClinicName+NewClinicAddress, or neither — after
/// approval the doctor adds their own clinic from their portal.
// Class (not a positional record): validation attributes on a record
// property throw InvalidOperationException during model validation, which
// made every invite link validate as a 500 -> "invalid invite" screen.
public class DoctorInviteValidateDto
{
    [Required, StringLength(200)] public string Token { get; set; } = "";
}
public class DoctorSignupDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string FullName { get; set; } = "";
    [Required, EmailAddress, StringLength(254)] public string Email { get; set; } = "";
    [Required, StringLength(32, MinimumLength = 7)] public string Phone { get; set; } = "";
    [Required, StringLength(256, MinimumLength = 12)] public string Password { get; set; } = "";
    [Required] public int SpecializationID { get; set; }
    [StringLength(100)] public string? LicenseNumber { get; set; }
    [StringLength(1000)] public string? Bio { get; set; }
    // Optional doctor photo: public https URL only (shape-checked, never fetched).
    [StringLength(1000)] public string? PhotoUrl { get; set; }
    [Range(0, 70)] public int? ExperienceYears { get; set; }
    public int? ClinicID { get; set; }
    /// Secret invite token from the admin-generated link. Required: there is
    /// no public doctor self-signup anymore.
    [StringLength(200)] public string? InviteToken { get; set; }
    [StringLength(150, MinimumLength = 2)] public string? NewClinicName { get; set; }
    [StringLength(500, MinimumLength = 3)] public string? NewClinicAddress { get; set; }
}

/// Admin approval activates the account. Linking a clinic is an OPTIONAL shortcut
/// (LinkClinic): by default the doctor adds their own clinic from their portal
/// after activation. When LinkClinic is true, clinic may be overridden and
/// price/duration/capacity are the assignment settings (defaults 300/30/no cap).
/// Admin generates a secret one-time doctor invite link.
public class CreateDoctorInviteDto
{
    [EmailAddress, StringLength(254)] public string? Email { get; set; }
    [StringLength(150)] public string? Name { get; set; }
    [Range(1, 30)] public int ExpiresInDays { get; set; } = 3;
}

public class ApproveDoctorDto
{
    public bool LinkClinic { get; set; }
    public int? ClinicID { get; set; }
    // Optional map pin, applied only when approval creates the requested new
    // clinic (never overwrites an existing clinic's pin). Pairing/range is
    // validated -> 400 invalid_coordinates.
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    // Optional location photos for the newly created clinic (same rule as
    // the pin: never applied to an existing clinic).
    [MaxLength(8)] public List<ClinicPhotoDto>? Photos { get; set; }
    [Range(0, 100000)] public decimal Price { get; set; } = 300;
    [Range(5, 240)] public int DurationMinutes { get; set; } = 30;
    [Range(1, 500)] public int? MaxPatientsPerDay { get; set; }
}

public class RejectDoctorDto
{
    [Required, StringLength(500, MinimumLength = 3)] public string Reason { get; set; } = "";
}

/// Add a real location photo to a clinic. Url must be a public https URL
/// (shape-checked only, never fetched by the server). SourceName and
/// Attribution are required: every photo carries its rights/credit line.
public class ClinicPhotoDto
{
    [Required, StringLength(1000, MinimumLength = 12)] public string Url { get; set; } = "";
    [Required, StringLength(200, MinimumLength = 2)] public string SourceName { get; set; } = "";
    [Required, StringLength(500, MinimumLength = 2)] public string Attribution { get; set; } = "";
    [StringLength(300)] public string? CaptionAr { get; set; }
    [StringLength(300)] public string? CaptionEn { get; set; }
    /// Facade | Entrance | Landmark | Street | Other (case-insensitive)
    [Required, StringLength(20)] public string Kind { get; set; } = "";
    /// Omitted = appended after the current last photo.
    [Range(0, 1000)] public int? SortOrder { get; set; }
}

/// Reorder a clinic's photos: the full set of its photo ids, in display order.
public class ClinicPhotoOrderDto
{
    [Required, MaxLength(8)] public int[] PhotoIds { get; set; } = Array.Empty<int>();
}

/// Doctor adds/edits their OWN clinic from the doctor portal. WorkingDays uses
/// .NET DayOfWeek (0=Sunday..6=Saturday); omitted = Saturday..Thursday.
/// Start/End are HH:mm Cairo wall-clock; omitted = 17:00-22:00.
public class MyClinicDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string Name { get; set; } = "";
    [Required, StringLength(500, MinimumLength = 3)] public string Address { get; set; } = "";
    [StringLength(100)] public string? City { get; set; }
    [StringLength(32)] public string? Phone { get; set; }
    [EmailAddress, StringLength(254)] public string? Email { get; set; }
    // Optional map pin: latitude+longitude together or neither (null clears).
    // Range/pairing is validated in the controller -> 400 invalid_coordinates.
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    // Optional location photos, saved atomically with the clinic. On create:
    // inserted with it. On edit: null = leave photos unchanged, a list
    // (possibly empty) replaces the whole set (shared-clinic guard applies).
    // Max 8; any invalid photo rejects the whole request before any write.
    [MaxLength(8)] public List<ClinicPhotoDto>? Photos { get; set; }
    [Range(0, 100000)] public decimal Price { get; set; } = 300;
    [Range(5, 240)] public int DurationMinutes { get; set; } = 30;
    [Range(1, 500)] public int? MaxPatientsPerDay { get; set; }
    [MaxLength(7)] public int[]? WorkingDays { get; set; }
    [StringLength(5)] public string? StartTime { get; set; }
    [StringLength(5)] public string? EndTime { get; set; }
}

/// PUT /api/doctor/profile/photo: the signed-in doctor sets/clears their own
/// photo. Public https URL only (shape-checked, never fetched); null/empty
/// clears it (frontend falls back to an initials avatar).
public class UpdateDoctorPhotoDto
{
    [StringLength(1000)] public string? PhotoUrl { get; set; }
}
