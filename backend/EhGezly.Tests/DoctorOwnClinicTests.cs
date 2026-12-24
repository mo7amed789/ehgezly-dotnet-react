using System.Reflection;
using EhGezly.Api.Controllers;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public class DoctorOwnClinicTests
{
    private static DoctorClinicsController Mine(EhGezly.Api.Data.AppDbContext db, int userId) =>
        As(new DoctorClinicsController(db), userId, "Doctor");

    private static MyClinicDto NewClinic(string name = "عيادة د. سارة الخاصة") => new()
    {
        Name = name,
        Address = "12 شارع التحرير",
        City = "الجيزة",
        Phone = "01099998888",
        Price = 600,
        DurationMinutes = 30,
        MaxPatientsPerDay = 12,
        WorkingDays = new[] { 6, 0, 1, 2, 3, 4 },
        StartTime = "17:00",
        EndTime = "22:00"
    };

    [Fact]
    public async Task ApprovedDoctor_AddsOwnClinic_LinkedScheduledAndBookable()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (status, body) = await Result(await Mine(db, DoctorUserId).Create(NewClinic()));
        Assert.Equal(201, status);
        var clinicId = body!.Value.GetProperty("clinic").GetProperty("clinicId").GetInt32();
        Assert.True(body.Value.GetProperty("clinic").GetProperty("isCreator").GetBoolean());
        Assert.True(body.Value.GetProperty("clinic").GetProperty("canEditClinicDetails").GetBoolean());

        db.ChangeTracker.Clear();
        var clinic = await db.Clinics.FirstAsync(c => c.ClinicID == clinicId);
        Assert.Equal(Doctor1, clinic.CreatedByDoctorID);
        Assert.Equal("الجيزة", clinic.City);
        var link = await db.DoctorClinics.FirstAsync(dc => dc.DoctorID == Doctor1 && dc.ClinicID == clinicId);
        Assert.True(link.IsActive);
        Assert.Equal(600m, link.ConsultationPrice);
        Assert.Equal(12, link.MaxPatientsPerDay);
        Assert.Equal(6, await db.DoctorSchedules.CountAsync(s =>
            s.DoctorID == Doctor1 && s.ClinicID == clinicId && s.IsActive));
        Assert.True(await db.DoctorSessions.AnyAsync(s =>
            s.DoctorID == Doctor1 && s.ClinicID == clinicId && s.IsActive && s.IsBookable));
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "clinic.created"));
        Assert.True(await db.Notifications.AnyAsync(n => n.UserID == AdminUserId));

        var (_, dirBody) = await Result(await Public(db).Doctors("سارة أحمد", null, null));
        Assert.True(dirBody!.Value.GetArrayLength() >= 1);

        var (listStatus, listBody) = await Result(await Mine(db, DoctorUserId).Mine());
        Assert.Equal(200, listStatus);
        Assert.Contains(listBody!.Value.EnumerateArray(),
            r => r.GetProperty("clinicId").GetInt32() == clinicId);
    }

    [Fact]
    public async Task PendingDoctor_AndPatient_CannotCreateClinic()
    {
        using var t = new TestDb();
        var db = t.Db;
        var pendingUser = new User
        {
            FullName = "د. معلّق", Email = "pending.doctor@example.com",
            Phone = "01055554444", NormalizedEmail = "pending.doctor@example.com",
            NormalizedPhone = "01055554444", IsActive = false
        };
        pendingUser.PasswordHash =
            new PasswordHasher<User>().HashPassword(pendingUser, "Doctor-Apply!2026#x");
        pendingUser.UserRoles.Add(new UserRole { RoleID = Lookup.RoleDoctor });
        db.Doctors.Add(new Doctor
        {
            User = pendingUser, SpecializationID = 1, IsActive = false,
            ApprovalStatus = DoctorApprovalStatuses.PendingApproval
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var pendingUserId = await db.Doctors.Where(d => d.User.Email == "pending.doctor@example.com")
            .Select(d => d.UserID).FirstAsync();
        var (pendingStatus, pendingBody) = await Result(await Mine(db, pendingUserId).Create(NewClinic()));
        Assert.Equal(403, pendingStatus);
        Assert.Equal("doctor_not_approved", pendingBody!.Value.GetProperty("code").GetString());

        var patientController = As(new DoctorClinicsController(db), PatientUserId, "Patient");
        var (patientStatus, _) = await Result(await patientController.Create(NewClinic()));
        Assert.Equal(403, patientStatus);
        var attr = typeof(DoctorClinicsController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.Equal("Doctor", attr!.Roles);
        Assert.False(await db.Clinics.AnyAsync(c => c.Name == "عيادة د. سارة الخاصة"));
    }

    [Fact]
    public async Task Edit_OwnClinicOk_SharedClinicDetailsForbidden_OtherDoctorsClinicNotFound()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (_, body) = await Result(await Mine(db, DoctorUserId).Create(NewClinic()));
        var clinicId = body!.Value.GetProperty("clinic").GetProperty("clinicId").GetInt32();

        // Creator edits details + own price/schedule.
        var edit = NewClinic("عيادة د. سارة الجديدة");
        edit.Price = 700;
        edit.WorkingDays = new[] { 6, 1, 3 };
        var (editStatus, _) = await Result(await Mine(db, DoctorUserId).Update(clinicId, edit));
        Assert.Equal(200, editStatus);
        db.ChangeTracker.Clear();
        Assert.Equal("عيادة د. سارة الجديدة",
            await db.Clinics.Where(c => c.ClinicID == clinicId).Select(c => c.Name).FirstAsync());
        Assert.Equal(3, await db.DoctorSchedules.CountAsync(s =>
            s.DoctorID == Doctor1 && s.ClinicID == clinicId && s.IsActive));

        // Shared seeded clinic (creator null, other doctors linked): details are
        // read-only for this doctor, but their own price/schedule may change.
        var shared = new MyClinicDto
        {
            Name = "اسم مغيّر", Address = "مدينة نصر، القاهرة", Price = 450,
            DurationMinutes = 30, WorkingDays = new[] { 6, 0 }, StartTime = "17:00", EndTime = "22:00"
        };
        var (sharedStatus, sharedBody) = await Result(await Mine(db, DoctorUserId).Update(Clinic1, shared));
        Assert.Equal(403, sharedStatus);
        Assert.Equal("clinic_shared_readonly", sharedBody!.Value.GetProperty("code").GetString());
        shared.Name = "مركز كير الطبي";
        shared.Phone = "0226700001";
        var (ownTermsStatus, _) = await Result(await Mine(db, DoctorUserId).Update(Clinic1, shared));
        Assert.Equal(200, ownTermsStatus);

        // Another doctor (user 5) has no assignment to my clinic: not found, no edit.
        var (otherStatus, _) = await Result(await Mine(db, 5).Update(clinicId, NewClinic()));
        Assert.Equal(404, otherStatus);
        var (otherToggle, _) = await Result(await Mine(db, 5)
            .SetAssignmentActive(clinicId, new ActiveDto { IsActive = false }));
        Assert.Equal(404, otherToggle);
    }

    [Fact]
    public async Task DeactivateAssignment_StopsBookingInThatClinic_ReactivateRestores()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (_, body) = await Result(await Mine(db, DoctorUserId).Create(NewClinic()));
        var clinicId = body!.Value.GetProperty("clinic").GetProperty("clinicId").GetInt32();
        Assert.True(await db.DoctorSessions.AnyAsync(s =>
            s.ClinicID == clinicId && s.IsActive && s.IsBookable));

        var (offStatus, _) = await Result(await Mine(db, DoctorUserId)
            .SetAssignmentActive(clinicId, new ActiveDto { IsActive = false }));
        Assert.Equal(200, offStatus);
        db.ChangeTracker.Clear();
        Assert.False(await db.DoctorClinics.Where(dc => dc.DoctorID == Doctor1 && dc.ClinicID == clinicId)
            .Select(dc => dc.IsActive).FirstAsync());
        Assert.False(await db.DoctorSessions.AnyAsync(s =>
            s.ClinicID == clinicId && s.IsActive && s.IsBookable));

        var (onStatus, _) = await Result(await Mine(db, DoctorUserId)
            .SetAssignmentActive(clinicId, new ActiveDto { IsActive = true }));
        Assert.Equal(200, onStatus);
        Assert.True(await db.DoctorSessions.AnyAsync(s =>
            s.ClinicID == clinicId && s.IsActive && s.IsBookable));
    }

    [Fact]
    public async Task InviteRegistration_ActivatesDoctorWhoThenAddsOwnClinic()
    {
        using var t = new TestDb();
        var db = t.Db;
        var clinicsBefore = await db.Clinics.CountAsync();
        var (_, inviteBody) = await Result(await AdminExtras(db).CreateDoctorInvite(
            new CreateDoctorInviteDto { Email = "independent.doctor@example.com" }));
        var token = inviteBody!.Value.GetProperty("token").GetString();
        db.ChangeTracker.Clear();
        var (regStatus, _) = await Result(await Auth(db).RegisterDoctor(new DoctorSignupDto
        {
            FullName = "د. مستقل", Email = "independent.doctor@example.com",
            Phone = "01077776666", Password = "Doctor-Apply!2026#x",
            SpecializationID = 1, InviteToken = token
        }));
        Assert.Equal(200, regStatus);
        db.ChangeTracker.Clear();
        var doctor = await db.Doctors.Include(d => d.User)
            .FirstAsync(d => d.User.Email == "independent.doctor@example.com");
        // The invite is the approval: active immediately, no clinic forced.
        Assert.True(doctor.IsActive && doctor.User.IsActive);
        Assert.Equal(clinicsBefore, await db.Clinics.CountAsync());
        Assert.False(await db.DoctorClinics.AnyAsync(dc => dc.DoctorID == doctor.DoctorID));

        var (loginStatus, _) = await Result(await Auth(db).Login(new LoginDto
        {
            Email = "independent.doctor@example.com", Password = "Doctor-Apply!2026#x"
        }));
        Assert.Equal(200, loginStatus);

        // The doctor then adds their own clinic and becomes bookable.
        var (createStatus, _) = await Result(await Mine(db, doctor.UserID)
            .Create(NewClinic("عيادة د. مستقل")));
        Assert.Equal(201, createStatus);
        Assert.True(await db.DoctorSessions.AnyAsync(s =>
            s.DoctorID == doctor.DoctorID && s.IsActive && s.IsBookable));
    }
}
