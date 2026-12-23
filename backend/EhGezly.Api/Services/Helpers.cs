using System.Security.Claims;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

public static class CairoTime
{
    private static readonly TimeZoneInfo Tz = Load();
    private static TimeZoneInfo Load()
    {
        // Low-3: try IANA then Windows id; the fixed UTC+2 fallback is wrong in
        // summer (UTC+3), so it is only a last resort and is logged via stderr once.
        try { return TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"); }
        catch
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Egypt Standard Time"); }
            catch
            {
                Console.Error.WriteLine("WARNING: Africa/Cairo tzdata unavailable; using fixed UTC+2 (wrong during DST).");
                return TimeZoneInfo.CreateCustomTimeZone("CairoFallback", TimeSpan.FromHours(2), "Cairo", "Cairo");
            }
        }
    }
    public static DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Tz);
    public static DateOnly Today => DateOnly.FromDateTime(Now);
    public static int NowMinutes => Now.Hour * 60 + Now.Minute;
    public static DateTime ToUtc(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        // Low-3: DST-gap times do not exist; shift forward to the first valid instant.
        while (Tz.IsInvalidTime(local)) local = local.AddMinutes(15);
        if (Tz.IsAmbiguousTime(local))
        {
            // Pick the earlier (DST) occurrence deterministically.
            var offsets = Tz.GetAmbiguousTimeOffsets(local);
            return DateTime.SpecifyKind(local - offsets.Max(), DateTimeKind.Utc);
        }
        return TimeZoneInfo.ConvertTimeToUtc(local, Tz);
    }
    public static DateTime FromUtc(DateTime value) => TimeZoneInfo.ConvertTimeFromUtc(
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc), Tz);
}

public static class CurrentUser
{
    // Low-12: malformed/absent claim -> 0 (callers turn that into 401/404), never 500.
    public static int Id(ClaimsPrincipal user) =>
        int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;
    public static bool Is(ClaimsPrincipal user, string role) => user.IsInRole(role);
}

public class ApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public static class Mapping
{
    public static object AppointmentDto(Appointment a)
    {
        // A payment that was ever successful: paid, partially refunded or fully refunded.
        var paid = a.Payments
            .Where(p => p.PaymentStatusID is Lookup.PayPaid or Lookup.PayPartial or Lookup.PayRefunded
                        || p.PaidAt != null)
            .OrderByDescending(p => p.PaymentID)
            .FirstOrDefault();
        var last = a.Payments.OrderByDescending(p => p.PaymentID).FirstOrDefault();
        var shown = paid ?? last;
        var financial = PaymentFinancials.Summary(a);
        return new
        {
            id = a.AppointmentID,
            sessionId = a.SessionID,
            doctorId = a.DoctorID,
            clinicId = a.ClinicID,
            patientId = a.PatientID,
            patientName = a.Patient.FullName,
            patientPhone = a.Patient.Phone,
            doctorName = a.DoctorClinic.Doctor.User.FullName,
            specialty = a.DoctorClinic.Doctor.Specialization.Name,
            clinicName = a.DoctorClinic.Clinic.Name,
            date = a.AppointmentDate.ToString("yyyy-MM-dd"),
            startMinutes = a.AppointmentTime.Hour * 60 + a.AppointmentTime.Minute,
            durationMinutes = a.DurationMinutes,
            price = a.ConsultationPrice,
            queueNumber = a.QueueNumber,
            status = Lookup.StatusName(a.BookingStatusID),
            paymentId = shown?.PaymentID,
            paymentAmount = shown?.Amount,
            paymentMethod = shown?.PaymentMethod?.MethodName,
            paymentStatus = shown is null ? null : Lookup.PaymentStatusName(shown.PaymentStatusID),
            paid = financial.FullyPaid,
            hasCapturedFunds = financial.HasCapturedFunds,
            financial,
            refundedAmount = Money.Major(financial.ConfirmedRefundedMinor),
            holdExpiresAt = a.HoldExpiresAt,
            rating = a.Review?.Rating,
            rescheduledFromId = a.RescheduledFromAppointmentID
        };
    }

    public static IQueryable<Appointment> WithDetails(this AppDbContext db) =>
        db.Appointments
            .Include(a => a.FinancialTerms)
            .Include(a => a.Patient)
            .Include(a => a.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.User)
            .Include(a => a.DoctorClinic).ThenInclude(dc => dc.Doctor).ThenInclude(d => d.Specialization)
            .Include(a => a.DoctorClinic).ThenInclude(dc => dc.Clinic)
            .Include(a => a.Payments).ThenInclude(p => p.PaymentMethod)
            .Include(a => a.Review);

    /// Resource scoping (B-28): union of every role the account actually holds, so
    /// multi-role accounts keep each capability; inactive clinic/doctor/patient
    /// rows drop out of staff scopes (patient keeps own history).
    public static async Task<IQueryable<Appointment>> ScopedAppointments(
        AppDbContext db, ClaimsPrincipal user)
    {
        var q = db.WithDetails();
        var uid = CurrentUser.Id(user);
        if (uid <= 0) return q.Where(a => false);
        if (user.IsInRole("PlatformAdmin")) return q;
        var isPatient = user.IsInRole("Patient");
        var isDoctor = user.IsInRole("Doctor");
        var clinicIds = user.IsInRole("Receptionist")
            ? await ReceptionistClinicIds(db, uid) : new List<int>();
        if (!isPatient && !isDoctor && clinicIds.Count == 0) return q.Where(a => false);
        return q.Where(a =>
            (isPatient && a.Patient.OwnerUserID == uid) ||
            (isDoctor && a.DoctorClinic.Doctor.UserID == uid && a.DoctorClinic.Doctor.IsActive &&
                a.DoctorClinic.IsActive && a.DoctorClinic.Clinic.IsActive && a.Patient.IsActive) ||
            (clinicIds.Contains(a.ClinicID) && a.DoctorClinic.Clinic.IsActive &&
                a.DoctorClinic.Doctor.IsActive && a.Patient.IsActive));
    }

    public static async Task<List<int>> ReceptionistClinicIds(AppDbContext db, int userId) =>
        await db.ClinicReceptionists
            .Where(cr => cr.Receptionist.UserID == userId && cr.IsActive &&
                         cr.Receptionist.IsActive && cr.Clinic.IsActive)
            .Select(cr => cr.ClinicID).ToListAsync();

    public static void Notify(AppDbContext db, int? userId, string title, string body, int? appointmentId = null)
    {
        if (userId is null) return;
        db.Notifications.Add(new Notification
        {
            UserID = userId.Value, Title = title, Body = body,
            RelatedAppointmentID = appointmentId
        });
        // B-46: single preference lookup (tracked local first, else one query).
        var pref = db.NotificationPreferences.Local.FirstOrDefault(p => p.UserID == userId.Value)
            ?? db.NotificationPreferences.AsNoTracking()
                .FirstOrDefault(p => p.UserID == userId.Value);
        if (pref is { EmailUpdatesEnabled: false }) return;
        // Dedupe per user+appointment+title so a retried mutation does not re-email.
        var dedupe = appointmentId is { } aid
            ? $"notify:{userId.Value}:{aid}:{title.GetHashCode(StringComparison.Ordinal):X}"
            : null;
        NotificationOutboxService.EnqueueEmail(db, userId, "InAppNotification", "generic_notification",
            new { title, body, appointmentId }, language: pref?.PreferredLanguage ?? "ar",
            deduplicationKey: dedupe);
    }

    public static void History(AppDbContext db, int appointmentId, int statusId, int? byUserId, string? reason = null)
    {
        db.AppointmentStatusHistory.Add(new AppointmentStatusHistory
        {
            AppointmentID = appointmentId, BookingStatusID = statusId,
            ChangedByUserID = byUserId, Reason = reason
        });
    }
}
