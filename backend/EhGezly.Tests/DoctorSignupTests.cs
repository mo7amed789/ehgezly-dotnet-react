using System.Reflection;
using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// Legacy pending doctor applications (created before invite-only signup)
/// must remain decidable by the admin. New doctors arrive via secret invite
/// links instead — see DoctorInviteTests.
public class DoctorSignupTests
{
    private const string Password = "Doctor-Apply!2026#x";

    /// Seed a pending applicant exactly as the old public signup left them:
    /// inactive user + inactive doctor, PendingApproval, no clinic link.
    private static async Task<int> SeedPendingAsync(AppDbContext db,
        string email = "new.doctor@example.com", string phone = "01012345678",
        int? requestedClinicId = Clinic1, string? newClinicName = null,
        string? newClinicAddress = null)
    {
        var user = new User
        {
            FullName = "د. طبيب جديد", Email = email, Phone = phone,
            NormalizedEmail = email, NormalizedPhone = phone, IsActive = false
        };
        user.PasswordHash = new PasswordHasher<User>().HashPassword(user, Password);
        user.UserRoles.Add(new UserRole { RoleID = Lookup.RoleDoctor });
        var doctor = new Doctor
        {
            User = user, SpecializationID = 1, IsActive = false,
            ApprovalStatus = DoctorApprovalStatuses.PendingApproval,
            LicenseNumber = "LIC-123", Bio = "خبرة في الباطنة", ExperienceYears = 7,
            RequestedClinicID = requestedClinicId,
            RequestedClinicName = newClinicName,
            RequestedClinicAddress = newClinicAddress
        };
        db.Doctors.Add(doctor);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return doctor.DoctorID;
    }

    [Fact]
    public async Task LegacyPending_CannotLogin_NotInPublicDirectory()
    {
        using var t = new TestDb();
        var db = t.Db;
        var doctorId = await SeedPendingAsync(db);

        var doctor = await db.Doctors.Include(d => d.User)
            .FirstAsync(d => d.DoctorID == doctorId);
        Assert.False(doctor.IsActive);
        Assert.False(doctor.User.IsActive);
        Assert.Equal(DoctorApprovalStatuses.PendingApproval, doctor.ApprovalStatus);
        Assert.Empty(await db.DoctorClinics
            .Where(dc => dc.DoctorID == doctorId).ToListAsync());

        var (loginStatus, loginBody) = await Result(await Auth(db).Login(
            new LoginDto { Email = "new.doctor@example.com", Password = Password }));
        Assert.Equal(403, loginStatus);
        Assert.Equal("doctor_pending_approval",
            loginBody!.Value.GetProperty("code").GetString());

        var (_, dirBody) = await Result(await Public(db).Doctors("طبيب جديد", null, null));
        Assert.Equal(0, dirBody!.Value.GetArrayLength());
    }

    [Fact]
    public async Task Approve_Activates_LinksClinicWithSettings_LoginAndDirectoryWork()
    {
        using var t = new TestDb();
        var db = t.Db;
        var doctorId = await SeedPendingAsync(db);

        var (listStatus, listBody) = await Result(
            await AdminExtras(db).DoctorApplications(null, "new.doctor"));
        Assert.Equal(200, listStatus);
        Assert.Equal(1, listBody!.Value.GetArrayLength());

        var (status, _) = await Result(await AdminExtras(db).ApproveDoctorApplication(
            doctorId, new ApproveDoctorDto
            { LinkClinic = true, Price = 500, DurationMinutes = 20, MaxPatientsPerDay = 25 }));
        Assert.Equal(200, status);

        db.ChangeTracker.Clear();
        var doctor = await db.Doctors.Include(d => d.User)
            .FirstAsync(d => d.DoctorID == doctorId);
        Assert.True(doctor.IsActive && doctor.User.IsActive);
        Assert.Equal(DoctorApprovalStatuses.Approved, doctor.ApprovalStatus);
        var link = await db.DoctorClinics.FirstAsync(dc => dc.DoctorID == doctorId);
        Assert.True(link.IsActive);
        Assert.Equal(500m, link.ConsultationPrice);
        Assert.Equal(20, link.ConsultationDurationMinutes);
        Assert.Equal(25, link.MaxPatientsPerDay);
        Assert.True(await db.DoctorSchedules
            .AnyAsync(s => s.DoctorID == doctorId && s.IsActive));
        Assert.True(await db.Notifications.AnyAsync(n => n.UserID == doctor.UserID));
        Assert.True(await db.AuditLogs
            .AnyAsync(a => a.Action == "doctor.application_approved"));

        var (loginStatus, _) = await Result(await Auth(db).Login(
            new LoginDto { Email = "new.doctor@example.com", Password = Password }));
        Assert.Equal(200, loginStatus);
        var (_, dirBody) = await Result(await Public(db).Doctors("طبيب جديد", null, null));
        Assert.Equal(1, dirBody!.Value.GetArrayLength());

        var (again, _) = await Result(await AdminExtras(db).ApproveDoctorApplication(
            doctorId, new ApproveDoctorDto()));
        Assert.Equal(409, again);
    }

    [Fact]
    public async Task Approve_NewClinicRequest_CreatesClinicOnlyWhenAdminLinksIt()
    {
        using var t = new TestDb();
        var db = t.Db;
        var clinicsBefore = await db.Clinics.CountAsync();
        var doctorId = await SeedPendingAsync(db, "clinic.doctor@example.com",
            "01098765432", requestedClinicId: null,
            newClinicName: "عيادة الشفاء",
            newClinicAddress: "شارع الجمهورية، القاهرة");
        Assert.Equal(clinicsBefore, await db.Clinics.CountAsync());

        var (status, body) = await Result(await AdminExtras(db).ApproveDoctorApplication(
            doctorId, new ApproveDoctorDto { LinkClinic = true }));
        Assert.Equal(200, status);
        Assert.Equal("عيادة الشفاء", body!.Value.GetProperty("clinicName").GetString());
        Assert.Equal(clinicsBefore + 1, await db.Clinics.CountAsync());
    }

    [Fact]
    public async Task Reject_WithReason_StaysInactive_LoginExplains_ToggleCannotBypass()
    {
        using var t = new TestDb();
        var db = t.Db;
        var doctorId = await SeedPendingAsync(db);

        var (toggleStatus, _) = await Result(await AdminExtras(db).SetDoctorActive(
            doctorId, new ActiveDto { IsActive = true }));
        Assert.Equal(409, toggleStatus);

        var (status, _) = await Result(await AdminExtras(db).RejectDoctorApplication(
            doctorId, new RejectDoctorDto { Reason = "رقم الترخيص غير موثق" }));
        Assert.Equal(200, status);
        db.ChangeTracker.Clear();
        var doctor = await db.Doctors.Include(d => d.User)
            .FirstAsync(d => d.DoctorID == doctorId);
        Assert.Equal(DoctorApprovalStatuses.Rejected, doctor.ApprovalStatus);
        Assert.False(doctor.IsActive || doctor.User.IsActive);
        Assert.True(await db.AuditLogs
            .AnyAsync(a => a.Action == "doctor.application_rejected"));

        var (loginStatus, loginBody) = await Result(await Auth(db).Login(
            new LoginDto { Email = "new.doctor@example.com", Password = Password }));
        Assert.Equal(403, loginStatus);
        Assert.Equal("doctor_application_rejected",
            loginBody!.Value.GetProperty("code").GetString());
        Assert.Contains("رقم الترخيص", loginBody.Value.GetProperty("error").GetString());
    }

    [Fact]
    public void ApplicationEndpoints_ArePlatformAdminOnly()
    {
        var attr = typeof(AdminExtrasController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(attr);
        Assert.Equal("PlatformAdmin", attr!.Roles);
        foreach (var name in new[]
                 { "DoctorApplications", "ApproveDoctorApplication", "RejectDoctorApplication" })
            Assert.NotNull(typeof(AdminExtrasController).GetMethod(name));
    }
}
