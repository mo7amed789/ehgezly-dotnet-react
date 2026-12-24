using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public class AuthAndPublicTests
{
    [Fact]
    public async Task ManualResetLink_ResetsOnce_InvalidatesOldPassword()
    {
        using var t = new TestDb();
        var db = t.Db;
        const string email = "patient@ehgezly.local";

        // Public request: same generic 200 for unknown and known emails, no
        // token anywhere in the response (nothing is emailed).
        var (unk, unkBody) = await Result(await Auth(db).PasswordResetRequest(
            new PasswordResetRequestDto { Email = "nobody@example.com" }));
        var (known, knownBody) = await Result(await Auth(db).PasswordResetRequest(
            new PasswordResetRequestDto { Email = "  PATIENT@ehgezly.local " }));
        Assert.Equal(200, unk);
        Assert.Equal(200, known);
        Assert.Equal(unkBody!.Value.GetRawText(), knownBody!.Value.GetRawText());
        // The admins were notified in-app exactly once (cooldown on repeat).
        await Auth(db).PasswordResetRequest(new PasswordResetRequestDto { Email = email });
        Assert.Equal(1, await db.Notifications.CountAsync(n => n.UserID == AdminUserId &&
            n.Title.Contains("إعادة تعيين")));

        // Admin generates the manual link and hands it over.
        var (linkStatus, linkBody) = await Result(await AdminExtras(db)
            .CreatePasswordResetLink(PatientUserId));
        Assert.Equal(200, linkStatus);
        var resetPath = linkBody!.Value.GetProperty("resetPath").GetString()!;
        Assert.StartsWith("/#resetPassword=", resetPath);
        var token = resetPath["/#resetPassword=".Length..];
        // Only the hash is stored.
        var stored = await db.PasswordResetLinks.SingleAsync();
        Assert.NotEqual(token, stored.TokenHash);
        Assert.Equal(PasswordResetLinks.Hash(token), stored.TokenHash);

        var (bad, badBody) = await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        {
            Token = "bogus-token", NewPassword = "NewPass@1234"
        }));
        Assert.Equal(400, bad);
        Assert.Contains("غير صالح", badBody!.Value.GetProperty("error").GetString());

        var (ok, _) = await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        {
            Token = token, NewPassword = "NewPass@1234"
        }));
        Assert.Equal(200, ok);

        var (oldLogin, _) = await Result(await Auth(db).Login(new LoginDto { Email = email, Password = TestKit.DemoPassword }));
        Assert.Equal(401, oldLogin);
        var (newLogin, newBody) = await Result(await Auth(db).Login(new LoginDto { Email = email, Password = "NewPass@1234" }));
        Assert.Equal(200, newLogin);
        Assert.Equal(PatientUserId, newBody!.Value.GetProperty("user").GetProperty("id").GetInt32());

        // Replay of the same link is rejected (single use).
        var (replay, _) = await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        {
            Token = token, NewPassword = "OtherPass@1234"
        }));
        Assert.Equal(400, replay);
    }

    [Fact]
    public async Task PasswordResetRequest_InactiveUser_GenericOkAndNoAdminNotification()
    {
        using var t = new TestDb();
        var db = t.Db;
        var user = await db.Users.FirstAsync(u => u.UserID == PatientUserId);
        user.IsActive = false;
        await db.SaveChangesAsync();
        var (st, _) = await Result(await Auth(db).PasswordResetRequest(
            new PasswordResetRequestDto { Email = user.Email }));
        Assert.Equal(200, st);
        Assert.Equal(0, await db.Notifications.CountAsync(n => n.UserID == AdminUserId &&
            n.Title.Contains("إعادة تعيين")));
    }

    [Fact]
    public async Task PublicProfiles_ReturnDoctorClinicsAndReviews_AndClinicDoctorHours()
    {
        using var t = new TestDb();
        var db = t.Db;

        var (d, db1) = await Result(await Public(db).DoctorProfile(Doctor1));
        Assert.Equal(200, d);
        var doc = db1!.Value;
        Assert.Equal("د. سارة أحمد", doc.GetProperty("doctorName").GetString());
        Assert.True(doc.GetProperty("clinics").GetArrayLength() >= 1);
        var clinic = doc.GetProperty("clinics").EnumerateArray().First(x => x.GetProperty("clinicId").GetInt32() == Clinic1);
        Assert.Equal(450m, clinic.GetProperty("price").GetDecimal());
        Assert.False(string.IsNullOrWhiteSpace(clinic.GetProperty("clinicAddress").GetString()));

        var (c, cb) = await Result(await Public(db).ClinicProfile(Clinic1));
        Assert.Equal(200, c);
        var cl = cb!.Value;
        Assert.True(cl.GetProperty("doctors").GetArrayLength() >= 1);
        Assert.Contains(cl.GetProperty("doctors").EnumerateArray(), x =>
            x.GetProperty("doctorId").GetInt32() == Doctor1 && x.GetProperty("price").GetDecimal() == 450m);
        Assert.Contains(cl.GetProperty("schedules").EnumerateArray(), s =>
            s.GetProperty("doctorId").GetInt32() == Doctor1 && s.GetProperty("dayOfWeek").GetInt32() == 0
            && s.GetProperty("startTime").GetString() == "09:00" && s.GetProperty("endTime").GetString() == "21:00");

        Assert.Equal(404, (await Result(await Public(db).DoctorProfile(9999))).Status);
        Assert.Equal(404, (await Result(await Public(db).ClinicProfile(9999))).Status);

        // Availability covers 30 days and reports sessions per day.
        var (av, avb) = await Result(await Public(db).Availability(Doctor1, Clinic1));
        Assert.Equal(200, av);
        Assert.True(avb!.Value.GetProperty("sessions").GetArrayLength() >= 29);
    }
}
