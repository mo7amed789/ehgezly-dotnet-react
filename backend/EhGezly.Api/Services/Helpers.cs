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
        try { return TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"); }
        catch { return TimeZoneInfo.CreateCustomTimeZone("CairoFallback", TimeSpan.FromHours(2), "Cairo", "Cairo"); }
    }
    public static DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Tz);
    public static DateOnly Today => DateOnly.FromDateTime(Now);
    public static int NowMinutes => Now.Hour * 60 + Now.Minute;
    public static DateTime ToUtc(DateOnly date, TimeOnly time) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time, DateTimeKind.Unspecified), Tz);
    public static DateTime FromUtc(DateTime value) => TimeZoneInfo.ConvertTimeFromUtc(
        DateTime.SpecifyKind(value, DateTimeKind.Utc), Tz);
}

public static class CurrentUser
{
    public static int Id(ClaimsPrincipal user) =>
        int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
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

    /// Resource scoping: patient = own family, doctor = own, receptionist = assigned clinics, admin = all.
    public static async Task<IQueryable<Appointment>> ScopedAppointments(
        AppDbContext db, ClaimsPrincipal user)
    {
        var q = db.WithDetails();
        var uid = CurrentUser.Id(user);
        if (user.IsInRole("PlatformAdmin")) return q;
        if (user.IsInRole("Patient"))
            return q.Where(a => a.Patient.OwnerUserID == uid);
        if (user.IsInRole("Doctor"))
            return q.Where(a => a.DoctorClinic.Doctor.UserID == uid);
        if (user.IsInRole("Receptionist"))
        {
            var clinicIds = await ReceptionistClinicIds(db, uid);
            return q.Where(a => clinicIds.Contains(a.ClinicID));
        }
        return q.Where(a => false);
    }

    public static async Task<List<int>> ReceptionistClinicIds(AppDbContext db, int userId) =>
        await db.ClinicReceptionists
            .Where(cr => cr.Receptionist.UserID == userId && cr.IsActive)
            .Select(cr => cr.ClinicID).ToListAsync();

    public static void Notify(AppDbContext db, int? userId, string title, string body, int? appointmentId = null)
    {
        if (userId is null) return;
        db.Notifications.Add(new Notification
        {
            UserID = userId.Value, Title = title, Body = body,
            RelatedAppointmentID = appointmentId
        });
        var language = db.NotificationPreferences.Local.FirstOrDefault(p => p.UserID == userId.Value)?.PreferredLanguage
            ?? db.NotificationPreferences.Where(p => p.UserID == userId.Value)
                .Select(p => p.PreferredLanguage).FirstOrDefault() ?? "ar";
        var updatesEnabled = db.NotificationPreferences.Local.FirstOrDefault(p => p.UserID == userId.Value)?.EmailUpdatesEnabled
            ?? db.NotificationPreferences.Where(p => p.UserID == userId.Value)
                .Select(p => (bool?)p.EmailUpdatesEnabled).FirstOrDefault() ?? true;
        if (!updatesEnabled) return;
        NotificationOutboxService.EnqueueEmail(db, userId, "InAppNotification", "generic_notification",
            new { title, body, appointmentId }, language: language, deduplicationKey: null);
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
