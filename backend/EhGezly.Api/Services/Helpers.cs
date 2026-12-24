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
    /// <summary>Cairo wall-clock instant with its UTC offset (ISO 8601 local time).</summary>
    public static DateTimeOffset ToOffset(DateOnly date, TimeOnly time)
    {
        var utc = ToUtc(date, time);
        return new DateTimeOffset(FromUtc(utc), Tz.GetUtcOffset(utc));
    }
}

public static class CurrentUser
{
    // Low-12: malformed/absent claim -> 0 (callers turn that into 401/404), never 500.
    public static int Id(ClaimsPrincipal user) =>
        int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;
    public static bool Is(ClaimsPrincipal user, string role) => user.IsInRole(role);
}

public class ApiException(int status, string message, string? code = null) : Exception(message)
{
    public int Status { get; } = status;
    /// <summary>Stable machine-readable error code for the frontend, when the contract defines one.</summary>
    public string? Code { get; } = code;
}

/// <summary>Clinic map-pin validation shared by every clinic create/edit path
/// (admin, doctor «عياداتي», admin approval creating a clinic).</summary>
public static class ClinicCoordinates
{
    public const string ErrorCode = "invalid_coordinates";
    public const string ErrorMessage =
        "إحداثيات الموقع غير صالحة: أرسل خط العرض (-90 إلى 90) وخط الطول (-180 إلى 180) معًا أو اتركهما فارغين";

    /// <summary>True when both are null (no pin / clear pin) or both are finite
    /// and in range. NaN/Infinity (not valid JSON numbers, but reachable via
    /// direct calls) are rejected.</summary>
    public static bool IsValid(double? latitude, double? longitude) =>
        (latitude is null && longitude is null) ||
        (latitude is { } lat && longitude is { } lng &&
         double.IsFinite(lat) && double.IsFinite(lng) &&
         lat is >= -90 and <= 90 && lng is >= -180 and <= 180);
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
            latitude = a.DoctorClinic.Clinic.Latitude,
            longitude = a.DoctorClinic.Clinic.Longitude,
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
            // No-show protection contract: ISO UTC instants or null; required only while the
            // booking is live, unconfirmed, has a deadline and holds no captured funds
            // (paid bookings are never auto-cancelled, so no confirmation is demanded).
            attendanceConfirmedAtUtc = a.AttendanceConfirmedAtUtc is { } confirmedAt
                ? DateTime.SpecifyKind(confirmedAt, DateTimeKind.Utc) : (DateTime?)null,
            attendanceConfirmationDeadlineUtc = a.AttendanceConfirmationDeadlineUtc is { } deadline
                ? DateTime.SpecifyKind(deadline, DateTimeKind.Utc) : (DateTime?)null,
            attendanceConfirmationRequired = a.AttendanceConfirmationDeadlineUtc is not null &&
                a.AttendanceConfirmedAtUtc is null &&
                a.BookingStatusID is Lookup.Pending or Lookup.Confirmed &&
                !a.Payments.Any(p => p.PaymentStatusID is Lookup.PayPaid or Lookup.PayPartial),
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

    /// N-01 per-action scopes: the union above is for reads (list/detail). Sensitive
    /// mutations must use the scope of the role performing the action, otherwise a
    /// multi-role account satisfies the check through an unrelated role (e.g. a
    /// Receptionist+Patient paying cash at a clinic they do not staff, or a
    /// Doctor+Patient reviewing/rescheduling another patient's appointment).
    /// Owner-only: the account's own patient rows; no PlatformAdmin bypass, because
    /// review/reschedule/pay-online are patient actions on one's own booking.
    public static IQueryable<Appointment> OwnerAppointments(AppDbContext db, ClaimsPrincipal user)
    {
        var q = db.WithDetails();
        var uid = CurrentUser.Id(user);
        if (uid <= 0 || !user.IsInRole("Patient")) return q.Where(a => false);
        return q.Where(a => a.Patient.OwnerUserID == uid);
    }

    /// Clinic-staff-only: appointments at clinics the account actively staffs as
    /// receptionist (same active checks as the union's receptionist branch).
    public static async Task<IQueryable<Appointment>> ClinicStaffAppointments(
        AppDbContext db, ClaimsPrincipal user)
    {
        var q = db.WithDetails();
        var uid = CurrentUser.Id(user);
        if (uid <= 0 || !user.IsInRole("Receptionist")) return q.Where(a => false);
        var clinicIds = await ReceptionistClinicIds(db, uid);
        if (clinicIds.Count == 0) return q.Where(a => false);
        return q.Where(a => clinicIds.Contains(a.ClinicID) && a.DoctorClinic.Clinic.IsActive &&
            a.DoctorClinic.Doctor.IsActive && a.Patient.IsActive);
    }

    /// Doctor-only: appointments where the account is the (active) doctor.
    public static IQueryable<Appointment> DoctorAppointments(AppDbContext db, ClaimsPrincipal user)
    {
        var q = db.WithDetails();
        var uid = CurrentUser.Id(user);
        if (uid <= 0 || !user.IsInRole("Doctor")) return q.Where(a => false);
        return q.Where(a => a.DoctorClinic.Doctor.UserID == uid && a.DoctorClinic.Doctor.IsActive &&
            a.DoctorClinic.IsActive && a.DoctorClinic.Clinic.IsActive && a.Patient.IsActive);
    }

    public static async Task<List<int>> ReceptionistClinicIds(AppDbContext db, int userId) =>
        await db.ClinicReceptionists
            .Where(cr => cr.Receptionist.UserID == userId && cr.IsActive &&
                         cr.Receptionist.IsActive && cr.Clinic.IsActive)
            .Select(cr => cr.ClinicID).ToListAsync();

    /// <summary>In-app notification only: this product sends no email, so
    /// every notification lands in the recipient's notification list and
    /// nowhere else. <paramref name="eventKey"/> is accepted for call-site
    /// stored and, with the filtered unique index, makes event notices exactly-once.</summary>
    public static void Notify(AppDbContext db, int? userId, string title, string body, int? appointmentId = null,
        string? eventKey = null)
    {
        if (userId is null) return;
        db.Notifications.Add(new Notification
        {
            UserID = userId.Value, Title = title, Body = body,
            RelatedAppointmentID = appointmentId, EventKey = eventKey
        });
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
