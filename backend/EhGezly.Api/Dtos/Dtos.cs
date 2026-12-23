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

public class VerifyEmailDto
{
    [Required, StringLength(512)] public string Token { get; set; } = "";
}

public class DemoLoginDto
{
    [Required, StringLength(32)] public string Role { get; set; } = "";
}

public class FamilyMemberDto
{
    [Required, StringLength(150, MinimumLength = 2)] public string FullName { get; set; } = "";
    [Required, StringLength(20)] public string RelationshipType { get; set; } = ""; // Son | Daughter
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

public class ForgotPasswordDto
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
    public bool EmailRemindersEnabled { get; set; } = true;
    public bool EmailUpdatesEnabled { get; set; } = true;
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

public class SessionDto
{
    [Required] public int DoctorID { get; set; }
    [Required] public int ClinicID { get; set; }
    [Required, StringLength(10, MinimumLength = 10)] public string Date { get; set; } = "";        // yyyy-MM-dd
    [Required, StringLength(5)] public string StartTime { get; set; } = "";   // HH:mm
    [Required, StringLength(5)] public string EndTime { get; set; } = "";     // HH:mm
    [Range(1, 500)] public int? MaxPatients { get; set; }
}
