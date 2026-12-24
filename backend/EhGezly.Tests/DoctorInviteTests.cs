using System.Reflection;
using EhGezly.Api.Controllers;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// Secret one-time doctor invite links replace public doctor self-signup.
/// The invite IS the approval: a valid link creates an active doctor who
/// then adds their own clinic. Only the token hash is stored.
public class DoctorInviteTests
{
    private const string Password = "Doctor-Invite!2026#x";

    private static DoctorSignupDto Signup(string? token,
        string email = "invited.doctor@example.com", string phone = "01012345678") => new()
    {
        FullName = "د. طبيب مدعو", Email = email, Phone = phone, Password = Password,
        SpecializationID = 1, LicenseNumber = "LIC-456", Bio = "خبرة في الباطنة",
        ExperienceYears = 7, InviteToken = token
    };

    private static async Task<string> CreateInviteAsync(
        EhGezly.Api.Data.AppDbContext db, string email = "invited.doctor@example.com", int days = 7)
    {
        var (status, body) = await Result(await AdminExtras(db).CreateDoctorInvite(
            new CreateDoctorInviteDto { Email = email, Name = "د. طبيب مدعو", ExpiresInDays = days }));
        Assert.Equal(201, status);
        var token = body!.Value.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Contains("/#doctorInvite=", body.Value.GetProperty("linkPath").GetString());
        db.ChangeTracker.Clear();
        return token!;
    }

    [Fact]
    public async Task ValidInvite_CreatesActiveDoctor_LoginWorks_TokenStoredHashedOnly()
    {
        using var t = new TestDb();
        var db = t.Db;
        var token = await CreateInviteAsync(db, "invited.doctor@example.com");

        // Only the hash is in the database, never the raw token.
        var stored = await db.DoctorInvites.SingleAsync();
        Assert.Equal(DoctorInvites.Hash(token), stored.TokenHash);
        Assert.NotEqual(token, stored.TokenHash);
        Assert.Equal(64, stored.TokenHash.Length);

        var (vStatus, vBody) = await Result(await Auth(db).ValidateDoctorInvite(new DoctorInviteValidateDto { Token = token }));
        Assert.Equal(200, vStatus);
        Assert.True(vBody!.Value.GetProperty("valid").GetBoolean());
        Assert.Equal("invited.doctor@example.com",
            vBody.Value.GetProperty("invitedEmail").GetString());

        var (status, _) = await Result(await Auth(db).RegisterDoctor(Signup(token)));
        Assert.Equal(200, status);

        db.ChangeTracker.Clear();
        var doctor = await db.Doctors.Include(d => d.User)
            .FirstAsync(d => d.User.Email == "invited.doctor@example.com");
        Assert.True(doctor.IsActive && doctor.User.IsActive);
        Assert.Equal(DoctorApprovalStatuses.Approved, doctor.ApprovalStatus);
        Assert.Equal(AdminUserId, doctor.ReviewedByUserID);
        // No clinic is forced: the doctor adds their own from the portal.
        Assert.Empty(await db.DoctorClinics
            .Where(dc => dc.DoctorID == doctor.DoctorID).ToListAsync());

        var invite = await db.DoctorInvites.SingleAsync();
        Assert.NotNull(invite.UsedAtUtc);
        Assert.Equal(doctor.DoctorID, invite.UsedByDoctorID);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "doctor.invite_created"));
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "doctor.invite_used"));

        var (loginStatus, _) = await Result(await Auth(db).Login(
            new LoginDto { Email = "invited.doctor@example.com", Password = Password }));
        Assert.Equal(200, loginStatus);
    }

    [Fact]
    public async Task NoToken_OrTamperedToken_NoDoctorRegistration()
    {
        using var t = new TestDb();
        var db = t.Db;
        foreach (var token in new string?[] { null, "", "not-a-real-token-0123456789" })
        {
            var (status, body) = await Result(await Auth(db).RegisterDoctor(Signup(token)));
            Assert.Equal(400, status);
            Assert.Equal("invite_invalid", body!.Value.GetProperty("code").GetString());
        }
        Assert.False(await db.Users.AnyAsync(u => u.Email == "invited.doctor@example.com"));

        var (vStatus, _) = await Result(await Auth(db).ValidateDoctorInvite(new DoctorInviteValidateDto { Token = "bogus" }));
        Assert.Equal(400, vStatus);
    }

    [Fact]
    public async Task Reused_Expired_Revoked_InvitesRejected()
    {
        using var t = new TestDb();
        var db = t.Db;

        // Reuse: first registration consumes the token.
        var token = await CreateInviteAsync(db);
        var (ok, _) = await Result(await Auth(db).RegisterDoctor(Signup(token)));
        Assert.Equal(200, ok);
        db.ChangeTracker.Clear();
        var (reuse, reuseBody) = await Result(await Auth(db).RegisterDoctor(
            Signup(token, "second.doctor@example.com", "01098765432")));
        Assert.Equal(400, reuse);
        Assert.Equal("invite_invalid", reuseBody!.Value.GetProperty("code").GetString());

        // Expired.
        var expiredToken = await CreateInviteAsync(db, "expired.doctor@example.com");
        var expired = await db.DoctorInvites
            .FirstAsync(i => i.TokenHash == DoctorInvites.Hash(expiredToken));
        expired.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var (expStatus, _) = await Result(await Auth(db).RegisterDoctor(
            Signup(expiredToken, "expired.doctor@example.com", "01055556666")));
        Assert.Equal(400, expStatus);

        // Revoked by admin; regenerate issues a fresh working link.
        var revokedToken = await CreateInviteAsync(db, "fresh.doctor@example.com");
        var revoked = await db.DoctorInvites.AsNoTracking()
            .FirstAsync(i => i.TokenHash == DoctorInvites.Hash(revokedToken));
        var (revStatus, _) = await Result(
            await AdminExtras(db).RevokeDoctorInvite(revoked.DoctorInviteID));
        Assert.Equal(200, revStatus);
        db.ChangeTracker.Clear();
        var (revReg, _) = await Result(await Auth(db).RegisterDoctor(
            Signup(revokedToken, "revoked.doctor@example.com", "01044443333")));
        Assert.Equal(400, revReg);

        var (regenStatus, regenBody) = await Result(
            await AdminExtras(db).RegenerateDoctorInvite(revoked.DoctorInviteID));
        Assert.Equal(201, regenStatus);
        var fresh = regenBody!.Value.GetProperty("token").GetString();
        Assert.NotEqual(revokedToken, fresh);
        db.ChangeTracker.Clear();
        var (freshStatus, _) = await Result(await Auth(db).RegisterDoctor(
            Signup(fresh, "fresh.doctor@example.com", "01022221111")));
        Assert.Equal(200, freshStatus);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "doctor.invite_revoked"));
    }

    [Fact]
    public async Task EmailBoundInvite_RejectsDifferentEmail()
    {
        using var t = new TestDb();
        var db = t.Db;
        var token = await CreateInviteAsync(db, "only.this.doctor@example.com");
        var (status, body) = await Result(await Auth(db).RegisterDoctor(
            Signup(token, "someone.else@example.com")));
        Assert.Equal(400, status);
        Assert.Equal("invite_email_mismatch", body!.Value.GetProperty("code").GetString());
        // The invite is not consumed by the failed attempt.
        db.ChangeTracker.Clear();
        Assert.Null((await db.DoctorInvites.SingleAsync()).UsedAtUtc);
    }

    [Fact]
    public void InviteEndpoints_ArePlatformAdminOnly()
    {
        var attr = typeof(AdminExtrasController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(attr);
        Assert.Equal("PlatformAdmin", attr!.Roles);
        foreach (var name in new[]
                 { "DoctorInvitesList", "CreateDoctorInvite", "RevokeDoctorInvite", "RegenerateDoctorInvite" })
            Assert.NotNull(typeof(AdminExtrasController).GetMethod(name));
    }
}
