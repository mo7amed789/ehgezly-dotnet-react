using EhGezly.Api.Controllers;
using EhGezly.Api.Dtos;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>Doctor photo (PhotoUrl): optional public https URL, settable via
/// invite registration, admin create/edit, and the doctor's own profile —
/// never by another doctor. No photo is seeded.</summary>
public class DoctorPhotoTests
{
    private const string Photo = "https://cdn.example-clinic.com/doctors/sara.jpg";

    private static DoctorProfileController Profile(EhGezly.Api.Data.AppDbContext db,
        int userId, string role = "Doctor") =>
        As(new DoctorProfileController(db), userId, role);

    [Fact]
    public async Task DoctorSetsOwnPhoto_ExposedPublicly_OtherDoctorUntouched()
    {
        using var t = new TestDb();
        var db = t.Db;
        Assert.Null(await db.Doctors.Where(d => d.DoctorID == Doctor1)
            .Select(d => d.PhotoUrl).FirstAsync()); // seed has no photos

        var (status, body) = await Result(await Profile(db, DoctorUserId)
            .UpdatePhoto(new UpdateDoctorPhotoDto { PhotoUrl = Photo }));
        Assert.Equal(200, status);
        Assert.Equal(Photo, body!.Value.GetProperty("photoUrl").GetString());

        var (_, dir) = await Result(await Public(db).Doctors(null, null, Clinic1));
        var card = dir!.Value.EnumerateArray()
            .Single(d => d.GetProperty("doctorId").GetInt32() == Doctor1);
        Assert.Equal(Photo, card.GetProperty("photoUrl").GetString());

        var (_, profile) = await Result(await Public(db).DoctorProfile(Doctor1));
        Assert.Equal(Photo, profile!.Value.GetProperty("photoUrl").GetString());

        var (_, clinicProfile) = await Result(await Public(db).ClinicProfile(Clinic1));
        var doctorRow = clinicProfile!.Value.GetProperty("doctors").EnumerateArray()
            .Single(d => d.GetProperty("doctorId").GetInt32() == Doctor1);
        Assert.Equal(Photo, doctorRow.GetProperty("photoUrl").GetString());

        // Another doctor (user 5) setting their own photo cannot touch Doctor1's:
        // identity comes from the token, there is no target id to abuse.
        Assert.Equal(200, (await Result(await Profile(db, 5).UpdatePhoto(
            new UpdateDoctorPhotoDto { PhotoUrl = "https://cdn.example-clinic.com/doctors/dina.jpg" }))).Status);
        db.ChangeTracker.Clear();
        Assert.Equal(Photo, await db.Doctors.Where(d => d.DoctorID == Doctor1)
            .Select(d => d.PhotoUrl).FirstAsync());

        // Patient role cannot use the endpoint at all.
        Assert.Equal(403, (await Result(await Profile(db, PatientUserId, "Patient")
            .UpdatePhoto(new UpdateDoctorPhotoDto { PhotoUrl = Photo }))).Status);

        // Clearing works (initials avatar fallback in the frontend).
        Assert.Equal(200, (await Result(await Profile(db, DoctorUserId)
            .UpdatePhoto(new UpdateDoctorPhotoDto { PhotoUrl = null }))).Status);
        db.ChangeTracker.Clear();
        Assert.Null(await db.Doctors.Where(d => d.DoctorID == Doctor1)
            .Select(d => d.PhotoUrl).FirstAsync());
    }

    [Fact]
    public async Task DoctorPhoto_RejectsUnsafeUrls_OnEveryPath()
    {
        using var t = new TestDb();
        var db = t.Db;
        foreach (var url in new[]
                 {
                     "http://cdn.example-clinic.com/sara.jpg",
                     "https://localhost/sara.jpg",
                     "https://127.0.0.1/sara.jpg",
                     "https://192.168.0.9/sara.jpg",
                     "https://clinic.internal/sara.jpg",
                     "https://cdn.example-clinic.com/sara.svg",
                     "https://cdn.example-clinic.com/sara.jpg.exe",
                     "https://cdn.example-clinic.com:8443/sara.jpg",
                     "/images/sara.jpg",
                     "javascript:alert(1)"
                 })
        {
            var (status, body) = await Result(await Profile(db, DoctorUserId)
                .UpdatePhoto(new UpdateDoctorPhotoDto { PhotoUrl = url }));
            Assert.Equal(400, status);
            Assert.Equal("invalid_photo_url", body!.Value.GetProperty("code").GetString());

            var (adminStatus, _) = await Result(await AdminExtras(db)
                .UpdateDoctor(Doctor1, new UpdateDoctorDto { PhotoUrl = url }));
            Assert.Equal(400, adminStatus);
        }
        db.ChangeTracker.Clear();
        Assert.Null(await db.Doctors.Where(d => d.DoctorID == Doctor1)
            .Select(d => d.PhotoUrl).FirstAsync());
    }

    [Fact]
    public async Task AdminCreateAndEditDoctor_WithPhoto()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (status, body) = await Result(await Admin(db).AddDoctor(new DoctorDto
        {
            FullName = "د. صورة جديدة", Email = "photo.doctor@example.com",
            Phone = "01066665555", Password = "Doctor-Photo!2026#x",
            SpecializationID = 1, ClinicID = Clinic1, Price = 300,
            DurationMinutes = 30, PhotoUrl = Photo
        }));
        Assert.Equal(200, status);
        Assert.Equal(Photo, body!.Value.GetProperty("photoUrl").GetString());
        var doctorId = body.Value.GetProperty("doctorId").GetInt32();

        // Unsafe photo on create: rejected, no doctor created.
        var (badStatus, _) = await Result(await Admin(db).AddDoctor(new DoctorDto
        {
            FullName = "د. مرفوض", Email = "bad.photo@example.com",
            Phone = "01066665556", Password = "Doctor-Photo!2026#x",
            SpecializationID = 1, ClinicID = Clinic1, Price = 300,
            DurationMinutes = 30, PhotoUrl = "https://127.0.0.1/x.jpg"
        }));
        Assert.Equal(400, badStatus);
        Assert.False(await db.Users.AnyAsync(u => u.Email == "bad.photo@example.com"));

        var (editStatus, editBody) = await Result(await AdminExtras(db).UpdateDoctor(doctorId,
            new UpdateDoctorDto { PhotoUrl = "https://cdn.example-clinic.com/doctors/new.jpg" }));
        Assert.Equal(200, editStatus);
        Assert.Equal("https://cdn.example-clinic.com/doctors/new.jpg",
            editBody!.Value.GetProperty("photoUrl").GetString());
    }

    [Fact]
    public async Task InviteRegistration_WithPhoto_SavedAndExposed()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (_, inviteBody) = await Result(await AdminExtras(db).CreateDoctorInvite(
            new CreateDoctorInviteDto { Email = "invited.photo@example.com" }));
        var token = inviteBody!.Value.GetProperty("token").GetString();
        db.ChangeTracker.Clear();

        // Unsafe photo: registration rejected and the invite stays usable.
        var (badStatus, badBody) = await Result(await Auth(db).RegisterDoctor(new DoctorSignupDto
        {
            FullName = "د. مدعو", Email = "invited.photo@example.com",
            Phone = "01077770000", Password = "Doctor-Apply!2026#x",
            SpecializationID = 1, InviteToken = token,
            PhotoUrl = "http://insecure.example.com/me.jpg"
        }));
        Assert.Equal(400, badStatus);
        Assert.Equal("invalid_photo_url", badBody!.Value.GetProperty("code").GetString());
        Assert.False(await db.Users.AnyAsync(u => u.Email == "invited.photo@example.com"));

        var (status, _) = await Result(await Auth(db).RegisterDoctor(new DoctorSignupDto
        {
            FullName = "د. مدعو", Email = "invited.photo@example.com",
            Phone = "01077770000", Password = "Doctor-Apply!2026#x",
            SpecializationID = 1, InviteToken = token, PhotoUrl = Photo
        }));
        Assert.Equal(200, status);
        db.ChangeTracker.Clear();
        var doctor = await db.Doctors.Include(d => d.User)
            .FirstAsync(d => d.User.Email == "invited.photo@example.com");
        Assert.Equal(Photo, doctor.PhotoUrl);
        var (_, profile) = await Result(await Public(db).DoctorProfile(doctor.DoctorID));
        Assert.Equal(Photo, profile!.Value.GetProperty("photoUrl").GetString());
    }
}
