using EhGezly.Api.Controllers;
using EhGezly.Api.Dtos;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>Clinic location photos: rights-carrying https URLs only, max 8,
/// shared-clinic guard, and atomic save inside the clinic create/edit flow.</summary>
public class ClinicPhotoTests
{
    private static DoctorClinicsController Mine(EhGezly.Api.Data.AppDbContext db, int userId) =>
        As(new DoctorClinicsController(db), userId, "Doctor");

    private static ClinicPhotoDto Photo(string url = "https://cdn.example-clinic.com/facade.jpg",
        string kind = "Facade", int? sort = null) => new()
    {
        Url = url, SourceName = "تصوير العيادة", Attribution = "© عيادات الدكتور عادل الفار",
        CaptionAr = "واجهة العيادة", CaptionEn = "Clinic facade", Kind = kind, SortOrder = sort
    };

    private static MyClinicDto MyClinic(List<ClinicPhotoDto>? photos = null,
        double? lat = null, double? lng = null) => new()
    {
        Name = "عيادة الصور", Address = "المنزلة، الدقهلية", City = "المنزلة",
        Price = 400, DurationMinutes = 30,
        WorkingDays = new[] { 6, 0, 1, 2, 3, 4 }, StartTime = "17:00", EndTime = "22:00",
        Latitude = lat, Longitude = lng, Photos = photos
    };

    [Fact]
    public async Task AdminAddPhoto_ExposedInPublicClinicPayloads()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (status, body) = await Result(await AdminExtras(db).AddClinicPhoto(Clinic1, Photo()));
        Assert.Equal(201, status);
        var photo = body!.Value.GetProperty("photo");
        Assert.Equal("Facade", photo.GetProperty("kind").GetString());
        Assert.Equal("تصوير العيادة", photo.GetProperty("sourceName").GetString());
        Assert.Equal("© عيادات الدكتور عادل الفار", photo.GetProperty("attribution").GetString());
        Assert.Equal("واجهة العيادة", photo.GetProperty("captionAr").GetString());

        var (_, profile) = await Result(await Public(db).ClinicProfile(Clinic1));
        var photos = profile!.Value.GetProperty("photos");
        Assert.Equal(1, photos.GetArrayLength());
        Assert.Equal("https://cdn.example-clinic.com/facade.jpg",
            photos[0].GetProperty("url").GetString());

        var (_, list) = await Result(await Public(db).Clinics());
        var row = list!.Value.EnumerateArray()
            .Single(c => c.GetProperty("id").GetInt32() == Clinic1);
        Assert.Equal(1, row.GetProperty("photos").GetArrayLength());

        var (_, doctorProfile) = await Result(await Public(db).DoctorProfile(Doctor1));
        var clinic = doctorProfile!.Value.GetProperty("clinics").EnumerateArray()
            .Single(c => c.GetProperty("clinicId").GetInt32() == Clinic1);
        Assert.Equal(1, clinic.GetProperty("photos").GetArrayLength());
    }

    [Fact]
    public async Task AddPhoto_RejectsUnsafeUrlsKindAndMissingRights()
    {
        using var t = new TestDb();
        var db = t.Db;
        foreach (var url in new[]
                 {
                     "http://cdn.example-clinic.com/facade.jpg",          // not https
                     "https://localhost/facade.jpg",
                     "https://127.0.0.1/facade.jpg",
                     "https://192.168.1.10/facade.jpg",
                     "https://10.0.0.5/facade.jpg",
                     "https://[::1]/facade.jpg",
                     "https://clinic.internal/facade.jpg",
                     "https://intranet/facade.jpg",                      // single label
                     "https://user:pass@cdn.example-clinic.com/f.jpg",   // credentials
                     "https://cdn.example-clinic.com:8443/f.jpg",        // non-443 port
                     "https://scontent.fbcdn.net/v/photo.jpg",           // Facebook CDN
                     "https://lh3.googleusercontent.com/photo.jpg",      // Google CDN
                     "https://cdn.example-clinic.com/facade.svg",
                     "https://cdn.example-clinic.com/" + new string('a', 1000) + ".jpg"
                 })
        {
            var (status, body) = await Result(await AdminExtras(db)
                .AddClinicPhoto(Clinic1, Photo(url)));
            Assert.Equal(400, status);
            Assert.Equal("invalid_photo_url", body!.Value.GetProperty("code").GetString());
        }
        var (kindStatus, kindBody) = await Result(await AdminExtras(db)
            .AddClinicPhoto(Clinic1, Photo(kind: "Interior")));
        Assert.Equal(400, kindStatus);
        Assert.Equal("invalid_photo_kind", kindBody!.Value.GetProperty("code").GetString());

        var noAttribution = Photo(); noAttribution.Attribution = " ";
        var (attrStatus, attrBody) = await Result(await AdminExtras(db)
            .AddClinicPhoto(Clinic1, noAttribution));
        Assert.Equal(400, attrStatus);
        Assert.Equal("photo_attribution_required", attrBody!.Value.GetProperty("code").GetString());

        Assert.Equal(0, await db.ClinicPhotos.CountAsync());
    }

    [Fact]
    public async Task PhotoCap_EightMax_NinthRejected()
    {
        using var t = new TestDb();
        var db = t.Db;
        for (var i = 0; i < 8; i++)
        {
            var (status, _) = await Result(await AdminExtras(db).AddClinicPhoto(Clinic1,
                Photo($"https://cdn.example-clinic.com/p{i}.jpg")));
            Assert.Equal(201, status);
        }
        var (ninth, body) = await Result(await AdminExtras(db).AddClinicPhoto(Clinic1,
            Photo("https://cdn.example-clinic.com/p9.jpg")));
        Assert.Equal(409, ninth);
        Assert.Equal("photo_limit", body!.Value.GetProperty("code").GetString());
        Assert.Equal(8, await db.ClinicPhotos.CountAsync(p => p.ClinicID == Clinic1));
    }

    [Fact]
    public async Task Doctor_ManagesOwnClinicPhotos_SharedClinicForbidden()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (_, created) = await Result(await Mine(db, DoctorUserId).Create(MyClinic()));
        var clinicId = created!.Value.GetProperty("clinic").GetProperty("clinicId").GetInt32();

        var (addStatus, addBody) = await Result(await Mine(db, DoctorUserId)
            .AddPhoto(clinicId, Photo()));
        Assert.Equal(201, addStatus);
        var photoId = addBody!.Value.GetProperty("photo").GetProperty("id").GetInt32();
        var (add2, _) = await Result(await Mine(db, DoctorUserId)
            .AddPhoto(clinicId, Photo("https://cdn.example-clinic.com/door.jpg", "Entrance")));
        Assert.Equal(201, add2);

        // Reorder + delete on own clinic.
        var ids = await db.ClinicPhotos.Where(p => p.ClinicID == clinicId)
            .OrderBy(p => p.SortOrder).Select(p => p.ClinicPhotoID).ToArrayAsync();
        var (reorderStatus, reorderBody) = await Result(await Mine(db, DoctorUserId)
            .ReorderPhotos(clinicId, new ClinicPhotoOrderDto { PhotoIds = ids.Reverse().ToArray() }));
        Assert.Equal(200, reorderStatus);
        Assert.Equal(ids[1], reorderBody!.Value.GetProperty("photos")[0]
            .GetProperty("id").GetInt32());
        var (badOrder, _) = await Result(await Mine(db, DoctorUserId)
            .ReorderPhotos(clinicId, new ClinicPhotoOrderDto { PhotoIds = new[] { ids[0] } }));
        Assert.Equal(400, badOrder);
        Assert.Equal(200, (await Result(await Mine(db, DoctorUserId)
            .DeletePhoto(clinicId, photoId))).Status);
        Assert.Equal(1, await db.ClinicPhotos.CountAsync(p => p.ClinicID == clinicId));

        // Shared seeded clinic: doctor works there but did not create it.
        var (sharedAdd, sharedBody) = await Result(await Mine(db, DoctorUserId)
            .AddPhoto(Clinic1, Photo()));
        Assert.Equal(403, sharedAdd);
        Assert.Equal("clinic_shared_readonly", sharedBody!.Value.GetProperty("code").GetString());
        // Another doctor's clinic (no assignment): not found.
        Assert.Equal(404, (await Result(await Mine(db, 5).AddPhoto(clinicId, Photo()))).Status);
        Assert.Equal(0, await db.ClinicPhotos.CountAsync(p => p.ClinicID == Clinic1));
    }

    [Fact]
    public async Task DoctorCreateClinic_WithLocationAndPhotos_Atomic()
    {
        using var t = new TestDb();
        var db = t.Db;
        var photos = new List<ClinicPhotoDto>
        {
            Photo(), Photo("https://cdn.example-clinic.com/door.jpg", "Entrance")
        };
        var (status, body) = await Result(await Mine(db, DoctorUserId)
            .Create(MyClinic(photos, 31.1679992, 31.7977545)));
        Assert.Equal(201, status);
        var clinic = body!.Value.GetProperty("clinic");
        Assert.Equal(31.1679992, clinic.GetProperty("latitude").GetDouble(), 7);
        Assert.Equal(2, clinic.GetProperty("photos").GetArrayLength());
        var clinicId = clinic.GetProperty("clinicId").GetInt32();
        Assert.Equal(2, await db.ClinicPhotos.CountAsync(p => p.ClinicID == clinicId));
        Assert.Equal(new[] { 0, 1 }, await db.ClinicPhotos
            .Where(p => p.ClinicID == clinicId).OrderBy(p => p.SortOrder)
            .Select(p => p.SortOrder).ToArrayAsync());
    }

    [Fact]
    public async Task DoctorCreateClinic_WithoutPhotosOrLocation_StillWorks()
    {
        using var t = new TestDb();
        var db = t.Db;
        var (status, body) = await Result(await Mine(db, DoctorUserId).Create(MyClinic()));
        Assert.Equal(201, status);
        var clinic = body!.Value.GetProperty("clinic");
        Assert.Equal(System.Text.Json.JsonValueKind.Null,
            clinic.GetProperty("latitude").ValueKind);
        Assert.Equal(0, clinic.GetProperty("photos").GetArrayLength());
    }

    [Fact]
    public async Task DoctorCreateClinic_InvalidPhoto_RejectsWholeRequest_NoClinicCreated()
    {
        using var t = new TestDb();
        var db = t.Db;
        var before = await db.Clinics.CountAsync();
        var photos = new List<ClinicPhotoDto>
        {
            Photo(), Photo("http://insecure.example.com/x.jpg")
        };
        var (status, body) = await Result(await Mine(db, DoctorUserId)
            .Create(MyClinic(photos, 31.1679992, 31.7977545)));
        Assert.Equal(400, status);
        Assert.Equal("invalid_photo_url", body!.Value.GetProperty("code").GetString());
        db.ChangeTracker.Clear();
        Assert.Equal(before, await db.Clinics.CountAsync());
        Assert.Equal(0, await db.ClinicPhotos.CountAsync());
        Assert.False(await db.Clinics.AnyAsync(c => c.Name == "عيادة الصور"));

        // Same atomicity for invalid coordinates with valid photos.
        var (coordStatus, coordBody) = await Result(await Mine(db, DoctorUserId)
            .Create(MyClinic(new List<ClinicPhotoDto> { Photo() }, 91, 31.7)));
        Assert.Equal(400, coordStatus);
        Assert.Equal("invalid_coordinates", coordBody!.Value.GetProperty("code").GetString());
        Assert.Equal(before, await db.Clinics.CountAsync());
    }

    [Fact]
    public async Task AdminCreateAndEditClinic_WithPhotos_AtomicReplace()
    {
        using var t = new TestDb();
        var db = t.Db;
        var dto = new ClinicDto
        {
            Name = "عيادة أدمن بالصور", Address = "المنزلة", Email = "photos@example.com",
            Latitude = 31.1679992, Longitude = 31.7977545,
            Photos = new List<ClinicPhotoDto> { Photo() }
        };
        var (status, body) = await Result(await Admin(db).AddClinic(dto));
        Assert.Equal(200, status);
        var clinicId = body!.Value.GetProperty("id").GetInt32();
        Assert.Equal(1, body.Value.GetProperty("photos").GetArrayLength());

        // Invalid photo on create: no clinic at all.
        var before = await db.Clinics.CountAsync();
        dto.Name = "عيادة مرفوضة";
        dto.Photos = new List<ClinicPhotoDto> { Photo("https://127.0.0.1/x.jpg") };
        Assert.Equal(400, (await Result(await Admin(db).AddClinic(dto))).Status);
        Assert.Equal(before, await db.Clinics.CountAsync());

        // Edit with a new set replaces; edit with null leaves photos alone;
        // edit with an invalid photo changes nothing.
        var edit = new ClinicDto
        {
            Name = "عيادة أدمن بالصور", Address = "المنزلة", Email = "photos@example.com",
            Latitude = 31.1679992, Longitude = 31.7977545,
            Photos = new List<ClinicPhotoDto>
            {
                Photo("https://cdn.example-clinic.com/street.jpg", "Street"),
                Photo("https://cdn.example-clinic.com/landmark.jpg", "Landmark")
            }
        };
        var (editStatus, editBody) = await Result(await AdminExtras(db)
            .UpdateClinic(clinicId, edit));
        Assert.Equal(200, editStatus);
        Assert.Equal(2, editBody!.Value.GetProperty("photos").GetArrayLength());

        edit.Photos = null; edit.Name = "عيادة أدمن المعدلة";
        Assert.Equal(200, (await Result(await AdminExtras(db)
            .UpdateClinic(clinicId, edit))).Status);
        Assert.Equal(2, await db.ClinicPhotos.CountAsync(p => p.ClinicID == clinicId));

        edit.Photos = new List<ClinicPhotoDto> { Photo("https://clinic.internal/x.jpg") };
        edit.Name = "اسم لا يجب أن يحفظ";
        Assert.Equal(400, (await Result(await AdminExtras(db)
            .UpdateClinic(clinicId, edit))).Status);
        db.ChangeTracker.Clear();
        Assert.Equal("عيادة أدمن المعدلة", await db.Clinics
            .Where(c => c.ClinicID == clinicId).Select(c => c.Name).FirstAsync());
        Assert.Equal(2, await db.ClinicPhotos.CountAsync(p => p.ClinicID == clinicId));

        // Empty list clears the set.
        edit.Photos = new List<ClinicPhotoDto>(); edit.Name = "عيادة أدمن المعدلة";
        Assert.Equal(200, (await Result(await AdminExtras(db)
            .UpdateClinic(clinicId, edit))).Status);
        Assert.Equal(0, await db.ClinicPhotos.CountAsync(p => p.ClinicID == clinicId));
    }

    [Fact]
    public async Task DoctorEditSharedClinic_PhotosChangeForbidden_SameSetAllowed()
    {
        using var t = new TestDb();
        var db = t.Db;
        Assert.Equal(201, (await Result(await AdminExtras(db)
            .AddClinicPhoto(Clinic1, Photo()))).Status);
        db.ChangeTracker.Clear();

        var shared = new MyClinicDto
        {
            Name = "مركز كير الطبي", Address = "مدينة نصر، القاهرة", Phone = "0226700001",
            Price = 450, DurationMinutes = 30,
            WorkingDays = new[] { 6, 0 }, StartTime = "17:00", EndTime = "22:00",
            Photos = new List<ClinicPhotoDto>
                { Photo("https://cdn.example-clinic.com/other.jpg") }
        };
        var (status, body) = await Result(await Mine(db, DoctorUserId).Update(Clinic1, shared));
        Assert.Equal(403, status);
        Assert.Equal("clinic_shared_readonly", body!.Value.GetProperty("code").GetString());

        // Echoing the identical set while changing only own price is fine.
        shared.Photos = new List<ClinicPhotoDto> { Photo() };
        shared.Price = 475;
        Assert.Equal(200, (await Result(await Mine(db, DoctorUserId)
            .Update(Clinic1, shared))).Status);
    }

    [Fact]
    public async Task Seed_HasNoClinicPhotos()
    {
        using var t = new TestDb();
        Assert.Equal(0, await t.Db.ClinicPhotos.CountAsync());
    }
}
