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

    /// B-11 (revised 2026-12-23 by owner decision): chart READ access for the
    /// treating doctor is granted by clinics where this doctor actually MET the
    /// patient (checked-in, in-consultation or completed) OR holds a standing
    /// Confirmed booking with the patient dated today or later (Cairo date), so
    /// the doctor can review the chart before the visit. A cancelled booking, or
    /// a past Confirmed booking the patient never showed up for, grants nothing.
    /// OwnAppointments already requires active assignment/doctor/clinic/patient.
    /// Clinical content stays scoped to this doctor's own records at those clinics.
    public static readonly int[] MetStatuses = { Lookup.CheckedIn, Lookup.InConsultation, Lookup.Completed };

    public static async Task<List<int>> ChartClinicIdsAsync(AppDbContext db, int doctorId, int patientId,
        DateOnly cairoToday) =>
        await OwnAppointments(db, doctorId)
            .Where(a => a.PatientID == patientId &&
                        (MetStatuses.Contains(a.BookingStatusID) ||
                         (a.BookingStatusID == Lookup.Confirmed && a.AppointmentDate >= cairoToday)))
            .Select(a => a.ClinicID).Distinct().ToListAsync();

    /// B-40: clinical writes only on a real encounter (checked-in or later);
    /// a standing Confirmed booking grants chart reading, never writing.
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
