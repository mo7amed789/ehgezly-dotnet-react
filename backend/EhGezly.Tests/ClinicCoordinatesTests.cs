using EhGezly.Api.Controllers;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>Clinic map pin (latitude/longitude): optional pair, range-checked
/// on every create/edit path, exposed in public/patient payloads, and guarded
/// by the same shared-clinic rule as the other public clinic details.</summary>
public class ClinicCoordinatesTests
{
    private const double Lat = 31.1679992, Lng = 31.7977545;

    private static DoctorClinicsController Mine(EhGezly.Api.Data.AppDbContext db, int userId) =>
        As(new DoctorClinicsController(db), userId, "Doctor");

    private static MyClinicDto MyClinic(double? lat = null, double? lng = null) => new()
    {
        Name = "عيادة الخريطة", Address = "12 شارع التحرير", City = "الجيزة",
        Price = 500, DurationMinutes = 30,
        WorkingDays = new[] { 6, 0, 1, 2, 3, 4 }, StartTime = "17:00", EndTime = "22:00",
        Latitude = lat, Longitude = lng
    };

    private static ClinicDto AdminClinic(double? lat = null, double? lng = null) => new()
    {
        Name = "عيادة أدمن بالخريطة", Address = "المنزلة، الدقهلية",
        Phone = "01099998888", Email = "map.clinic@example.com",
        Latitude = lat, Longitude = lng
    };

    [Fact]
    public async Task AdminCreate_WithCoordinates_SavedAndExposedPublicly()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (status, body) = await Result(await Admin(db).AddClinic(AdminClinic(Lat, Lng)));
        Assert.Equal(200, status);
        Assert.Equal(Lat, body!.Value.GetProperty("latitude").GetDouble(), 7);
        Assert.Equal(Lng, body.Value.GetProperty("longitude").GetDouble(), 7);
        var clinicId = body.Value.GetProperty("id").GetInt32();

        db.ChangeTracker.Clear();
        var saved = await db.Clinics.FirstAsync(c => c.ClinicID == clinicId);
        Assert.Equal(Lat, saved.Latitude);
        Assert.Equal(Lng, saved.Longitude);

        // Public clinic list + clinic profile carry the pin.
        var (_, list) = await Result(await Public(db).Clinics());
        var row = list!.Value.EnumerateArray()
            .Single(c => c.GetProperty("id").GetInt32() == clinicId);
        Assert.Equal(Lat, row.GetProperty("latitude").GetDouble(), 7);
        Assert.Equal(Lng, row.GetProperty("longitude").GetDouble(), 7);
        var (_, profile) = await Result(await Public(db).ClinicProfile(clinicId));
        Assert.Equal(Lat, profile!.Value.GetProperty("latitude").GetDouble(), 7);

        // Admin list read-back (edit form) carries it too.
        var (_, adminList) = await Result(await AdminExtras(db).Clinics());
        var adminRow = adminList!.Value.EnumerateArray()
            .Single(c => c.GetProperty("id").GetInt32() == clinicId);
        Assert.Equal(Lng, adminRow.GetProperty("longitude").GetDouble(), 7);
    }

    [Fact]
    public async Task AdminCreate_InvalidCoordinates_Rejected400_NothingSaved()
    {
        using var t = new TestDb();
        var db = t.Db;
        var before = await db.Clinics.CountAsync();
        foreach (var (lat, lng) in new (double?, double?)[]
                 { (91, Lng), (-90.0001, Lng), (Lat, 181), (Lat, -180.5),
                   (Lat, null), (null, Lng), (double.NaN, Lng), (Lat, double.PositiveInfinity) })
        {
            var (status, body) = await Result(await Admin(db).AddClinic(AdminClinic(lat, lng)));
            Assert.Equal(400, status);
            Assert.Equal("invalid_coordinates", body!.Value.GetProperty("code").GetString());
        }
        db.ChangeTracker.Clear();
        Assert.Equal(before, await db.Clinics.CountAsync());

        // Boundary values are valid; no pin at all is valid.
        Assert.Equal(200, (await Result(await Admin(db).AddClinic(AdminClinic(-90, 180)))).Status);
        Assert.Equal(200, (await Result(await Admin(db).AddClinic(AdminClinic()))).Status);
    }

    [Fact]
    public async Task AdminUpdate_SetClearAndInvalidCoordinates()
    {
        using var t = new TestDb();
        var db = t.Db;
        var dto = AdminClinic(Lat, Lng);
        dto.Name = "مركز كير الطبي"; dto.Address = "مدينة نصر، القاهرة"; dto.Phone = "0226700001";
        var (status, body) = await Result(await AdminExtras(db).UpdateClinic(Clinic1, dto));
        Assert.Equal(200, status);
        Assert.Equal(Lat, body!.Value.GetProperty("latitude").GetDouble(), 7);

        // Invalid update: 400 and the stored pin is untouched.
        var bad = AdminClinic(200, Lng);
        bad.Name = dto.Name; bad.Address = dto.Address; bad.Phone = dto.Phone;
        var (badStatus, badBody) = await Result(await AdminExtras(db).UpdateClinic(Clinic1, bad));
        Assert.Equal(400, badStatus);
        Assert.Equal("invalid_coordinates", badBody!.Value.GetProperty("code").GetString());
        db.ChangeTracker.Clear();
        Assert.Equal(Lat, await db.Clinics.Where(c => c.ClinicID == Clinic1)
            .Select(c => c.Latitude).FirstAsync());

        // Sending both null clears the pin.
        var clear = AdminClinic();
        clear.Name = dto.Name; clear.Address = dto.Address; clear.Phone = dto.Phone;
        Assert.Equal(200, (await Result(await AdminExtras(db).UpdateClinic(Clinic1, clear))).Status);
        db.ChangeTracker.Clear();
        Assert.Null(await db.Clinics.Where(c => c.ClinicID == Clinic1)
            .Select(c => c.Latitude).FirstAsync());
    }

    [Fact]
    public async Task DoctorCreateAndEditOwnClinic_WithCoordinates()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (status, body) = await Result(await Mine(db, DoctorUserId).Create(MyClinic(Lat, Lng)));
        Assert.Equal(201, status);
        var clinic = body!.Value.GetProperty("clinic");
        var clinicId = clinic.GetProperty("clinicId").GetInt32();
        Assert.Equal(Lat, clinic.GetProperty("latitude").GetDouble(), 7);
        Assert.Equal(Lng, clinic.GetProperty("longitude").GetDouble(), 7);

        // Public doctor directory card + doctor profile expose the pin per clinic.
        var (_, dir) = await Result(await Public(db).Doctors(null, null, clinicId));
        var card = dir!.Value.EnumerateArray().Single();
        Assert.Equal(Lat, card.GetProperty("latitude").GetDouble(), 7);
        var (_, profile) = await Result(await Public(db).DoctorProfile(Doctor1));
        var profileClinic = profile!.Value.GetProperty("clinics").EnumerateArray()
            .Single(c => c.GetProperty("clinicId").GetInt32() == clinicId);
        Assert.Equal(Lng, profileClinic.GetProperty("longitude").GetDouble(), 7);

        // Creator moves the pin, then clears it.
        Assert.Equal(200, (await Result(await Mine(db, DoctorUserId)
            .Update(clinicId, MyClinic(30.0444, 31.2357)))).Status);
        db.ChangeTracker.Clear();
        Assert.Equal(30.0444, await db.Clinics.Where(c => c.ClinicID == clinicId)
            .Select(c => c.Latitude).FirstAsync());
        Assert.Equal(200, (await Result(await Mine(db, DoctorUserId)
            .Update(clinicId, MyClinic()))).Status);
        db.ChangeTracker.Clear();
        Assert.Null(await db.Clinics.Where(c => c.ClinicID == clinicId)
            .Select(c => c.Latitude).FirstAsync());

        // Invalid pairs are refused on create and update alike.
        foreach (var (lat, lng) in new (double?, double?)[] { (91, Lng), (Lat, null), (null, Lng) })
        {
            var (cs, cb) = await Result(await Mine(db, DoctorUserId).Create(MyClinic(lat, lng)));
            Assert.Equal(400, cs);
            Assert.Equal("invalid_coordinates", cb!.Value.GetProperty("code").GetString());
            var (us, ub) = await Result(await Mine(db, DoctorUserId).Update(clinicId, MyClinic(lat, lng)));
            Assert.Equal(400, us);
            Assert.Equal("invalid_coordinates", ub!.Value.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Doctor_CannotChangeCoordinatesOfSharedClinicTheyDoNotOwn()
    {
        using var t = new TestDb();
        var db = t.Db;
        // Admin pins the shared seeded clinic (creator null, several doctors).
        var pin = AdminClinic(Lat, Lng);
        pin.Name = "مركز كير الطبي"; pin.Address = "مدينة نصر، القاهرة"; pin.Phone = "0226700001";
        Assert.Equal(200, (await Result(await AdminExtras(db).UpdateClinic(Clinic1, pin))).Status);
        db.ChangeTracker.Clear();

        // Same public details, different pin only -> shared-clinic guard fires.
        var move = new MyClinicDto
        {
            Name = "مركز كير الطبي", Address = "مدينة نصر، القاهرة", Phone = "0226700001",
            Price = 450, DurationMinutes = 30,
            WorkingDays = new[] { 6, 0 }, StartTime = "17:00", EndTime = "22:00",
            Latitude = 30.0, Longitude = 31.0
        };
        var (status, body) = await Result(await Mine(db, DoctorUserId).Update(Clinic1, move));
        Assert.Equal(403, status);
        Assert.Equal("clinic_shared_readonly", body!.Value.GetProperty("code").GetString());
        db.ChangeTracker.Clear();
        Assert.Equal(Lat, await db.Clinics.Where(c => c.ClinicID == Clinic1)
            .Select(c => c.Latitude).FirstAsync());

        // Clearing the pin is equally forbidden; echoing the same pin while
        // changing only own price/schedule still works.
        move.Latitude = null; move.Longitude = null;
        Assert.Equal(403, (await Result(await Mine(db, DoctorUserId).Update(Clinic1, move))).Status);
        move.Latitude = Lat; move.Longitude = Lng; move.Price = 475;
        Assert.Equal(200, (await Result(await Mine(db, DoctorUserId).Update(Clinic1, move))).Status);
    }

    [Fact]
    public async Task Seed_ElManzalaDemoClinicHasDocumentedPin_OthersHaveNone()
    {
        using var t = new TestDb();
        var db = t.Db;
        var clinics = await db.Clinics.OrderBy(c => c.ClinicID).ToListAsync();
        Assert.Equal(4, clinics.Count);
        Assert.All(clinics.Take(3), c =>
        {
            Assert.Null(c.Latitude);
            Assert.Null(c.Longitude);
        });
        var manzala = clinics[3];
        Assert.Equal("عيادات الدكتور عادل الفار", manzala.Name);
        Assert.Equal("المنزلة", manzala.City);
        Assert.Equal(Lat, manzala.Latitude);
        Assert.Equal(Lng, manzala.Longitude);
        // Linked to an existing demo doctor (د. يوسف عادل = doctor 4), bookable.
        Assert.True(await db.DoctorClinics.AnyAsync(dc =>
            dc.DoctorID == 4 && dc.ClinicID == manzala.ClinicID && dc.IsActive));
        var (_, dir) = await Result(await Public(db).Doctors(null, null, manzala.ClinicID));
        var card = dir!.Value.EnumerateArray().Single();
        Assert.Equal(Lat, card.GetProperty("latitude").GetDouble(), 7);
        Assert.Equal(Lng, card.GetProperty("longitude").GetDouble(), 7);
    }

    [Fact]
    public async Task AdminApprovalCreatingClinic_AppliesPin_InvalidPinRejected()
    {
        using var t = new TestDb();
        var db = t.Db;
        var user = new User
        {
            FullName = "د. منتظر", Email = "pending.map@example.com", Phone = "01055550000",
            NormalizedEmail = "pending.map@example.com", NormalizedPhone = "01055550000",
            IsActive = false
        };
        user.UserRoles.Add(new UserRole { RoleID = Lookup.RoleDoctor });
        var doctor = new Doctor
        {
            User = user, SpecializationID = 1, IsActive = false,
            ApprovalStatus = DoctorApprovalStatuses.PendingApproval,
            RequestedClinicName = "عيادة الموافقة", RequestedClinicAddress = "المنزلة"
        };
        db.Doctors.Add(doctor);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var (badStatus, badBody) = await Result(await AdminExtras(db)
            .ApproveDoctorApplication(doctor.DoctorID,
                new ApproveDoctorDto { LinkClinic = true, Latitude = Lat })); // one without the other
        Assert.Equal(400, badStatus);
        Assert.Equal("invalid_coordinates", badBody!.Value.GetProperty("code").GetString());
        Assert.False(await db.Clinics.AnyAsync(c => c.Name == "عيادة الموافقة"));

        var (status, body) = await Result(await AdminExtras(db)
            .ApproveDoctorApplication(doctor.DoctorID,
                new ApproveDoctorDto { LinkClinic = true, Latitude = Lat, Longitude = Lng }));
        Assert.Equal(200, status);
        Assert.Equal(Lat, body!.Value.GetProperty("latitude").GetDouble(), 7);
        db.ChangeTracker.Clear();
        var clinic = await db.Clinics.FirstAsync(c => c.Name == "عيادة الموافقة");
        Assert.Equal(Lat, clinic.Latitude);
        Assert.Equal(Lng, clinic.Longitude);
    }

    [Fact]
    public async Task DatabaseCheckConstraint_RejectsInvalidPinDirectly()
    {
        using var t = new TestDb();
        var db = t.Db;
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Clinics (Name, Address, Latitude, Longitude, IsActive, CreatedAt) " +
            "VALUES ('x', 'y', 91, 31, 1, '2026-01-01')"));
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Clinics (Name, Address, Latitude, Longitude, IsActive, CreatedAt) " +
            "VALUES ('x', 'y', 31, NULL, 1, '2026-01-01')"));
    }
}
