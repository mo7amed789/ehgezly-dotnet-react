using System.Globalization;
using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Services;

/// <summary>Shared treating-doctor scoping and doctor-only DTO projections for Round 7B.</summary>
public static class DoctorScope
{
    public static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    public static DateTime? Utc(DateTime? value) => value is null ? null : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc);
    public static string Day(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static Task<int?> DoctorIdAsync(AppDbContext db, int userId) =>
        db.Doctors.Where(d => d.UserID == userId && d.IsActive)
            .Select(d => (int?)d.DoctorID).SingleOrDefaultAsync();

    public static IQueryable<Appointment> OwnAppointments(AppDbContext db, int doctorId) => db.Appointments
        .Where(a => a.DoctorID == doctorId && a.DoctorClinic.IsActive && a.DoctorClinic.Doctor.IsActive &&
                    a.DoctorClinic.Clinic.IsActive && a.Patient.IsActive);

    public static IQueryable<CareCase> OwnCases(AppDbContext db, int doctorId) => db.CareCases
        .Where(c => c.DoctorId == doctorId && c.Clinic.IsActive && c.Patient.IsActive &&
            db.DoctorClinics.Any(dc => dc.DoctorID == c.DoctorId && dc.ClinicID == c.ClinicId &&
                dc.IsActive && dc.Doctor.IsActive));

    public static IQueryable<CareFollowUp> OwnFollowUps(AppDbContext db, int doctorId) => db.CareFollowUps
        .Where(f => f.DoctorId == doctorId && f.Clinic.IsActive && f.Patient.IsActive &&
            db.DoctorClinics.Any(dc => dc.DoctorID == f.DoctorId && dc.ClinicID == f.ClinicId &&
                dc.IsActive && dc.Doctor.IsActive));

    /// B-11: clinics where this doctor actually MET the patient (checked-in,
    /// in-consultation or completed). A cancelled/future booking grants nothing.
    public static readonly int[] MetStatuses = { Lookup.CheckedIn, Lookup.InConsultation, Lookup.Completed };

    public static async Task<List<int>> MetClinicIdsAsync(AppDbContext db, int doctorId, int patientId) =>
        await OwnAppointments(db, doctorId)
            .Where(a => a.PatientID == patientId && MetStatuses.Contains(a.BookingStatusID))
            .Select(a => a.ClinicID).Distinct().ToListAsync();

    /// B-40: clinical writes only on a real encounter (not cancelled/future).
    public static bool EncounterWritable(Appointment a) => MetStatuses.Contains(a.BookingStatusID);

    public static async Task<List<int>> ActiveClinicIdsAsync(AppDbContext db, int doctorId) =>
        await db.DoctorClinics.Where(dc => dc.DoctorID == doctorId && dc.IsActive &&
                dc.Doctor.IsActive && dc.Clinic.IsActive)
            .OrderBy(dc => dc.ClinicID).Select(dc => dc.ClinicID).ToListAsync();

    public static object FollowUpDto(CareFollowUp f, DateTime now) => new
    {
        id = f.Id, caseId = f.CareCaseId, patientId = f.PatientId, doctorId = f.DoctorId, clinicId = f.ClinicId,
        sourceAppointmentId = f.SourceAppointmentId, bookedAppointmentId = f.BookedAppointmentId,
        lastMissedAppointmentId = f.LastMissedAppointmentId, lastMissedAtUtc = Utc(f.LastMissedAtUtc),
        lastMissedKind = f.LastMissedKind,
        isMissed = f.Status is FollowUpStates.NeedsRescheduling or FollowUpStates.MissedAppointment,
        dueAtUtc = Utc(f.DueAtUtc), recommendedDueAtUtc = Utc(f.RecommendedDueAtUtc), plan = f.Plan, status = f.Status,
        isOverdue = FollowUpStates.Active.Contains(f.Status, StringComparer.Ordinal) && f.DueAtUtc < now,
        createdAtUtc = Utc(f.CreatedAtUtc), updatedAtUtc = Utc(f.UpdatedAtUtc)
    };

    public static object MilestoneDto(CareCaseMilestone m, DateOnly today) => new
    {
        milestoneId = m.Id, caseId = m.CareCaseId, title = m.Title, description = m.Description,
        targetDate = Day(m.TargetDate), status = m.Status, linkedAppointmentId = m.LinkedAppointmentId,
        createdAtUtc = Utc(m.CreatedAtUtc), updatedAtUtc = Utc(m.UpdatedAtUtc),
        completedAtUtc = Utc(m.CompletedAtUtc),
        isOverdue = m.Status == MilestoneStates.Pending && m.TargetDate < today
    };

    public static object CaseHeaderDto(CareCase c, string patientName, string? patientPhone, string clinicName) => new
    {
        caseId = c.Id, patientId = c.PatientId, doctorId = c.DoctorId, patientName, patientPhone,
        clinicId = c.ClinicId, clinicName, title = c.Label, label = c.Label,
        priority = c.Priority, summary = c.Summary, ongoingPlan = c.OngoingPlan,
        status = c.Status, version = c.Version, sourceAppointmentId = c.SourceAppointmentId,
        createdAtUtc = Utc(c.CreatedAtUtc), updatedAtUtc = Utc(c.UpdatedAtUtc),
        closedAtUtc = Utc(c.ClosedAtUtc), closedOutcome = c.ClosedOutcome,
        reopenCount = c.ReopenCount, lastReopenedAtUtc = Utc(c.LastReopenedAtUtc)
    };
}
