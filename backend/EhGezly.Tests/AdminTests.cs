using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public class AdminTests
{
    [Fact]
    public async Task Users_CannotDeactivateSelf_AndDeactivationTakesEffect()
    {
        using var t = new TestDb();
        var db = t.Db;
        var ctrl = AdminExtras(db);

        var (self, selfBody) = await Result(await ctrl.SetUserActive(AdminUserId, new ActiveDto { IsActive = false }));
        Assert.Equal(400, self);
        Assert.Contains("حسابك الحالي", selfBody!.Value.GetProperty("error").GetString());

        var (ok, okBody) = await Result(await ctrl.SetUserActive(PatientUserId, new ActiveDto { IsActive = false }));
        Assert.Equal(200, ok);
        Assert.False(okBody!.Value.GetProperty("isActive").GetBoolean());
        db.ChangeTracker.Clear();
        Assert.False((await db.Users.FindAsync(PatientUserId))!.IsActive);

        // The last active admin cannot be deactivated by another admin account either.
        var second = new User { FullName = "مدير ثانٍ", Email = "admin2@ehgezly.test", Phone = "01099999999", IsActive = true };
        second.UserRoles.Add(new UserRole { RoleID = Lookup.RoleAdmin });
        db.Users.Add(second);
        await db.SaveChangesAsync();
        var ctrl2 = As(new AdminExtrasController(db), second.UserID, "PlatformAdmin");
        // Deactivate the second admin first, then the seeded one is the last active admin.
        Assert.Equal(200, (await Result(await AdminExtras(db).SetUserActive(second.UserID, new ActiveDto { IsActive = false }))).Status);
        Assert.Equal(400, (await Result(await AdminExtras(db).SetUserActive(AdminUserId, new ActiveDto { IsActive = false }))).Status);

        var (list, listBody) = await Result(await ctrl2.Users());
        Assert.Equal(200, list);
        Assert.Contains(listBody!.Value.EnumerateArray(), u =>
            u.GetProperty("id").GetInt32() == PatientUserId && !u.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task Receptionists_CanBeCreated_Listed_AndDeactivated_WithDuplicateGuards()
    {
        using var t = new TestDb();
        var db = t.Db;
        var ctrl = AdminExtras(db);

        var dto = new ReceptionistDto
        {
            FullName = "سلمى استقبال", Email = "salma@ehgezly.test", Phone = "01011112222",
            Password = "Xq7!mZ9#vLp4@wR8", ClinicID = Clinic1
        };
        var (created, body) = await Result(await ctrl.AddReceptionist(dto));
        Assert.Equal(200, created);
        var id = body!.Value.GetProperty("id").GetInt32();

        // Duplicate email or phone is rejected.
        Assert.Equal(409, (await Result(await ctrl.AddReceptionist(new ReceptionistDto
        {
            FullName = "أخرى", Email = "salma@ehgezly.test", Phone = "01011113333", Password = "Xq7!mZ9#vLp4@wR8", ClinicID = Clinic1
        }))).Status);
        Assert.Equal(409, (await Result(await ctrl.AddReceptionist(new ReceptionistDto
        {
            FullName = "أخرى", Email = "other@ehgezly.test", Phone = "01011112222", Password = "Xq7!mZ9#vLp4@wR8", ClinicID = Clinic1
        }))).Status);
        // Inactive/unknown clinic rejected.
        Assert.Equal(400, (await Result(await ctrl.AddReceptionist(new ReceptionistDto
        {
            FullName = "أخرى", Email = "third@ehgezly.test", Phone = "01011114444", Password = "Xq7!mZ9#vLp4@wR8", ClinicID = 999
        }))).Status);

        // New receptionist can log in and gets the Receptionist role.
        var (login, loginBody) = await Result(await Auth(db).Login(new LoginDto
        {
            Email = "salma@ehgezly.test", Password = "Xq7!mZ9#vLp4@wR8"
        }));
        Assert.Equal(200, login);
        Assert.Contains("Receptionist", loginBody!.Value.GetProperty("user").GetProperty("roles")
            .EnumerateArray().Select(r => r.GetString()));

        // Round 8 (B-10): deactivating flips the receptionist ROLE only; the user
        // account stays active (account activation is SetUserActive's separate job,
        // so a multi-role user is not locked out by one role toggle).
        var (deact, _) = await Result(await ctrl.SetReceptionistActive(id, new ActiveDto { IsActive = false }));
        Assert.Equal(200, deact);
        db.ChangeTracker.Clear();
        var row = await db.Receptionists.Include(r => r.User).AsNoTracking().FirstAsync(r => r.ReceptionistID == id);
        Assert.False(row.IsActive);
        Assert.True(row.User.IsActive);

        var (list, listBody) = await Result(await ctrl.Receptionists());
        Assert.Equal(200, list);
        Assert.Contains(listBody!.Value.EnumerateArray(), r =>
            r.GetProperty("id").GetInt32() == id
            && !r.GetProperty("isActive").GetBoolean()
            && r.GetProperty("clinics").GetArrayLength() == 1);
    }

    [Fact]
    public async Task Assignments_ToggleDrivesSessions_AndAddingDoctorGeneratesSchedule()
    {
        using var t = new TestDb();
        var db = t.Db;
        var today = CairoTime.Today;

        // AddAssignment Doctor1 → Clinic2 succeeds, creates default schedules + sessions.
        var (added, _) = await Result(await Admin(db).AddAssignment(new AssignmentDto
        {
            DoctorID = Doctor1, ClinicID = 2, Price = 350, DurationMinutes = 20
        }));
        Assert.Equal(200, added);
        Assert.Equal(7, await db.DoctorSchedules.CountAsync(s => s.DoctorID == Doctor1 && s.ClinicID == 2 && s.IsActive));
        Assert.Equal(30, await db.DoctorSessions.CountAsync(s => s.DoctorID == Doctor1 && s.ClinicID == 2 && s.SessionDate >= today));

        // Duplicate assignment rejected.
        Assert.Equal(409, (await Result(await Admin(db).AddAssignment(new AssignmentDto
        {
            DoctorID = Doctor1, ClinicID = 2, Price = 350, DurationMinutes = 20
        }))).Status);

        var (list, lb) = await Result(await AdminExtras(db).Assignments());
        Assert.Equal(200, list);
        Assert.Contains(lb!.Value.EnumerateArray(), x =>
            x.GetProperty("doctorId").GetInt32() == Doctor1
            && x.GetProperty("clinicId").GetInt32() == 2
            && x.GetProperty("isActive").GetBoolean());

        // Deactivate assignment → its sessions for future dates are removed.
        var (off, _) = await Result(await AdminExtras(db).SetAssignmentActive(Doctor1, 2, new ActiveDto { IsActive = false }));
        Assert.Equal(200, off);
        Assert.False(await db.DoctorSessions.AnyAsync(s => s.DoctorID == Doctor1 && s.ClinicID == 2 && s.SessionDate >= today));

        // Reactivate → sessions return.
        var (on, _) = await Result(await AdminExtras(db).SetAssignmentActive(Doctor1, 2, new ActiveDto { IsActive = true }));
        Assert.Equal(200, on);
        Assert.Equal(30, await db.DoctorSessions.CountAsync(s => s.DoctorID == Doctor1 && s.ClinicID == 2 && s.SessionDate >= today));

        // Deactivating a doctor removes their sessions across clinics and frees them from public listing.
        var (doff, _) = await Result(await AdminExtras(db).SetDoctorActive(Doctor1, new ActiveDto { IsActive = false }));
        Assert.Equal(200, doff);
        Assert.False(await db.DoctorSessions.AnyAsync(s => s.DoctorID == Doctor1 && s.SessionDate >= today));
        var (pub, pubBody) = await Result(await Public(db).DoctorProfile(Doctor1));
        Assert.Equal(404, pub);

        var (don, _) = await Result(await AdminExtras(db).SetDoctorActive(Doctor1, new ActiveDto { IsActive = true }));
        Assert.Equal(200, don);
        Assert.Equal(30, await db.DoctorSessions.CountAsync(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate >= today));

        // Unknown assignment → 404.
        Assert.Equal(404, (await Result(await AdminExtras(db).SetAssignmentActive(999, 999, new ActiveDto()))).Status);
    }

    [Fact]
    public async Task Admin_AddDoctor_GeneratesDefaultScheduleAndSessionsImmediately()
    {
        using var t = new TestDb();
        var db = t.Db;
        var today = CairoTime.Today;
        var (st, body) = await Result(await Admin(db).AddDoctor(new DoctorDto
        {
            FullName = "د. كريم جديد", Email = "karim@ehgezly.test", Phone = "01022223333",
            Password = "Xq7!mZ9#vLp4@wR8", SpecializationID = 1, Subtitle = "استشاري",
            ClinicID = Clinic1, Price = 500, DurationMinutes = 45
        }));
        Assert.Equal(200, st);
        var doctorId = body!.Value.GetProperty("doctorId").GetInt32();
        Assert.Equal(7, await db.DoctorSchedules.CountAsync(s => s.DoctorID == doctorId && s.IsActive));
        Assert.Equal(30, await db.DoctorSessions.CountAsync(s => s.DoctorID == doctorId && s.SessionDate >= today));
        Assert.True(await db.DoctorSessions.AnyAsync(s => s.DoctorID == doctorId && s.SessionDate == today && s.StartTime == new TimeOnly(9, 0)));
    }

    [Fact]
    public async Task ReviewsModeration_HidesFromPublicProfile_AndMasksPatientName()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today;
        var sid = await db.DoctorSessions.AsNoTracking()
            .Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1 && s.SessionDate == date)
            .Select(s => s.SessionID).FirstAsync();
        var appt = new Appointment
        {
            DoctorID = Doctor1, ClinicID = Clinic1, PatientID = PatientSelfId, BookedByUserID = PatientUserId,
            BookingStatusID = Lookup.Completed, AppointmentDate = date, AppointmentTime = new TimeOnly(10, 0),
            DurationMinutes = 30, ConsultationPrice = 450, QueueNumber = 1, SessionID = sid
        };
        db.Appointments.Add(appt);
        await db.SaveChangesAsync();
        db.Reviews.Add(new Review { AppointmentID = appt.AppointmentID, Rating = 5, Comment = "طبيب ممتاز" });
        await db.SaveChangesAsync();

        var (revs, rb) = await Result(await AdminExtras(db).Reviews());
        Assert.Equal(200, revs);
        var reviewId = rb!.Value.EnumerateArray().First(x => x.GetProperty("appointmentId").GetInt32() == appt.AppointmentID)
            .GetProperty("reviewId").GetInt32();

        // Visible by default in the public doctor profile, with the patient's family name masked.
        var (_, p1) = await Result(await Public(db).DoctorProfile(Doctor1));
        Assert.Equal(1, p1!.Value.GetProperty("reviewCount").GetInt32());
        Assert.Equal(5, p1.Value.GetProperty("rating").GetDouble());
        var shown = p1.Value.GetProperty("reviews").EnumerateArray().Single();
        Assert.Equal("طبيب ممتاز", shown.GetProperty("comment").GetString());
        Assert.Equal("عمر ح.", shown.GetProperty("patientName").GetString());

        // Hide → disappears from profile and from the count.
        var (hide, _) = await Result(await AdminExtras(db).SetReviewVisibility(reviewId, new ReviewVisibilityDto { IsVisible = false }));
        Assert.Equal(200, hide);
        var (_, p2) = await Result(await Public(db).DoctorProfile(Doctor1));
        Assert.Equal(0, p2!.Value.GetProperty("reviewCount").GetInt32());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, p2.Value.GetProperty("rating").ValueKind);

        // Show again → returns.
        Assert.Equal(200, (await Result(await AdminExtras(db).SetReviewVisibility(reviewId, new ReviewVisibilityDto { IsVisible = true }))).Status);
        var (_, p3) = await Result(await Public(db).DoctorProfile(Doctor1));
        Assert.Equal(1, p3!.Value.GetProperty("reviewCount").GetInt32());
        Assert.Equal(404, (await Result(await AdminExtras(db).SetReviewVisibility(9999, new ReviewVisibilityDto()))).Status);
    }

    [Fact]
    public async Task ContactForm_IsStored_AndAppearsInAdminInbox_UnreadThenRead()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (st, body) = await Result(await Public(db).Contact(new ContactDto
        {
            FullName = "زائر الموقع", Email = "Visitor@Example.com", Phone = "01000001111",
            Subject = "استفسار", Message = "كيف أحجز موعداً؟"
        }));
        Assert.Equal(200, st);
        var id = body!.Value.GetProperty("id").GetInt32();

        var (list, lb) = await Result(await AdminExtras(db).ContactMessages());
        Assert.Equal(200, list);
        var row = lb!.Value.EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == id);
        Assert.Equal("visitor@example.com", row.GetProperty("email").GetString());
        Assert.False(row.GetProperty("isRead").GetBoolean());

        Assert.Equal(200, (await Result(await AdminExtras(db).MarkContactRead(id))).Status);
        db.ChangeTracker.Clear();
        Assert.True((await db.ContactMessages.AsNoTracking().FirstAsync(m => m.ContactMessageID == id)).IsRead);
    }
}
