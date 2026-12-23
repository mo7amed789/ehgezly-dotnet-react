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
    public async Task ForgotPassword_DemoToken_ResetsOnce_InvalidatesOldPassword_AndOldTokens()
    {
        using var t = new TestDb();
        var db = t.Db;
        const string email = "patient@ehgezly.local";
        var patient = await db.Users.FirstAsync(u => u.UserID == PatientUserId);

        // Always-OK response for unknown emails (no account enumeration) and single-use token.
        var (unk, unkBody) = await Result(await Auth(db).ForgotPassword(new ForgotPasswordDto { Email = "nobody@example.com" }));
        Assert.Equal(200, unk);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, unkBody!.Value.GetProperty("demo").ValueKind);

        var (forgot, fb) = await Result(await Auth(db).ForgotPassword(new ForgotPasswordDto { Email = "  PATIENT@ehgezly.local " }));
        Assert.Equal(200, forgot);
        var token = fb!.Value.GetProperty("demo").GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));

        var (bad, badBody) = await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        {
            Token = (token ?? "") + "x", NewPassword = "NewPass@1234"
        }));
        Assert.Equal(400, bad);
        Assert.Contains("غير صالح", badBody!.Value.GetProperty("error").GetString());

        // Successful reset.
        var (ok, _) = await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        {
            Token = token!, NewPassword = "NewPass@1234"
        }));
        Assert.Equal(200, ok);

        // Old password fails, new password works.
        var (oldLogin, _) = await Result(await Auth(db).Login(new LoginDto { Email = email, Password = TestKit.DemoPassword }));
        Assert.Equal(401, oldLogin);
        var (newLogin, newBody) = await Result(await Auth(db).Login(new LoginDto { Email = email, Password = "NewPass@1234" }));
        Assert.Equal(200, newLogin);
        Assert.Equal(PatientUserId, newBody!.Value.GetProperty("user").GetProperty("id").GetInt32());

        // Same token replayed → rejected (fingerprint bound to the old hash).
        var (replay, _) = await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        {
            Token = token!, NewPassword = "Another@1234"
        }));
        Assert.Equal(400, replay);

        // A fresh token works; replaying it after the password changed (which changes the
        // stored hash fingerprint) is rejected.
        var token2 = (await Result(await Auth(db).ForgotPassword(new ForgotPasswordDto { Email = email })))!
            .Body!.Value.GetProperty("demo").GetProperty("token").GetString();
        Assert.Equal(200, (await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        {
            Token = token2!, NewPassword = "Third@1234Zz9!"
        }))).Status);
        Assert.Equal(400, (await Result(await Auth(db).ResetPassword(new ResetPasswordDto
        {
            Token = token2!, NewPassword = "Fourth@1234Zz9!"
        }))).Status);
    }

    [Fact]
    public async Task ForgotPassword_InactiveUser_GetsNoToken()
    {
        using var t = new TestDb();
        var db = t.Db;
        var user = await db.Users.FirstAsync(u => u.UserID == PatientUserId);
        user.IsActive = false;
        await db.SaveChangesAsync();
        var (st, body) = await Result(await Auth(db).ForgotPassword(new ForgotPasswordDto { Email = user.Email }));
        Assert.Equal(200, st);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, body!.Value.GetProperty("demo").ValueKind);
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
