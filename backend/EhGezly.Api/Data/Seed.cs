using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Data;

/// <summary>
/// Reference-data seed (always) + optional demo data. Demo accounts are seeded ONLY when
/// includeDemoData is true AND the host is Development AND a demo password is supplied via
/// configuration (Demo:Password / Demo__Password). There is deliberately NO built-in demo
/// password constant: without a configured password, no demo users are created.
/// </summary>
public static class Seed
{
    public static async Task RunAsync(AppDbContext db, bool includeDemoData = false,
        string? demoPassword = null, bool isDevelopment = false)
    {
        // Schema is owned exclusively by EF Core migrations. This method only inserts
        // reference/demo data and is idempotent; it never creates or alters tables.
        await SeedLookupsAsync(db);

        var demo = includeDemoData && isDevelopment && !string.IsNullOrWhiteSpace(demoPassword);
        if (demo && !await db.Users.AnyAsync())
            await SeedDemoAsync(db, demoPassword!);

        // Session reconciliation only (no default-schedule creation) in the normal path.
        // Default 9:00-21:00 schedules are created only for demo/dev seeding, where the
        // demo doctors have no schedules of their own.
        await EnsureSessionsAsync(db, createDefaultSchedules: demo);
    }

    /// <summary>Per-table lookup upsert: repairs partial state (e.g. Roles present but
    /// BookingStatuses missing) and validates fixed IDs/names instead of assuming all-or-nothing.</summary>
    private static async Task SeedLookupsAsync(AppDbContext db)
    {
        await UpsertAsync(db, db.Genders, new[]
        {
            new Gender { GenderID = 1, GenderName = "Male" },
            new Gender { GenderID = 2, GenderName = "Female" }
        }, x => x.GenderID, x => x.GenderName);
        await UpsertAsync(db, db.Roles, new[]
        {
            new Role { RoleID = Lookup.RoleAdmin, RoleName = "PlatformAdmin" },
            new Role { RoleID = Lookup.RoleDoctor, RoleName = "Doctor" },
            new Role { RoleID = Lookup.RolePatient, RoleName = "Patient" },
            new Role { RoleID = Lookup.RoleReceptionist, RoleName = "Receptionist" }
        }, x => x.RoleID, x => x.RoleName);
        await UpsertAsync(db, db.BookingStatuses, new[]
        {
            new BookingStatus { BookingStatusID = 1, StatusName = "Pending", SortOrder = 1 },
            new BookingStatus { BookingStatusID = 2, StatusName = "Confirmed", SortOrder = 2 },
            new BookingStatus { BookingStatusID = 3, StatusName = "CheckedIn", SortOrder = 3 },
            new BookingStatus { BookingStatusID = 4, StatusName = "InConsultation", SortOrder = 4 },
            new BookingStatus { BookingStatusID = 5, StatusName = "Completed", SortOrder = 5 },
            new BookingStatus { BookingStatusID = 6, StatusName = "Cancelled", SortOrder = 6 },
            new BookingStatus { BookingStatusID = 7, StatusName = "NoShow", SortOrder = 7 },
            new BookingStatus { BookingStatusID = 8, StatusName = "Rescheduled", SortOrder = 8 }
        }, x => x.BookingStatusID, x => x.StatusName);
        await UpsertAsync(db, db.PaymentStatuses, new[]
        {
            new PaymentStatus { PaymentStatusID = 1, StatusName = "Pending" },
            new PaymentStatus { PaymentStatusID = 2, StatusName = "Paid" },
            new PaymentStatus { PaymentStatusID = 3, StatusName = "Failed" },
            new PaymentStatus { PaymentStatusID = 4, StatusName = "Cancelled" },
            new PaymentStatus { PaymentStatusID = 5, StatusName = "Refunded" },
            new PaymentStatus { PaymentStatusID = 6, StatusName = "PartiallyRefunded" }
        }, x => x.PaymentStatusID, x => x.StatusName);
        await UpsertAsync(db, db.PaymentMethods, new[]
        {
            new PaymentMethod { PaymentMethodID = 1, MethodName = "Cash" },
            new PaymentMethod { PaymentMethodID = 2, MethodName = "Card" },
            new PaymentMethod { PaymentMethodID = 3, MethodName = "Online" }
        }, x => x.PaymentMethodID, x => x.MethodName);

        // Specializations are name-keyed (generated IDs): insert only the missing names.
        var existingSpecs = await db.Specializations.Select(x => x.Name).ToListAsync();
        foreach (var name in new[] { "Cardiology", "Dermatology", "Dentistry", "Neurology", "Pediatrics", "Ophthalmology" })
            if (!existingSpecs.Contains(name))
                db.Specializations.Add(new Specialization { Name = name });
        await db.SaveChangesAsync();
    }

    private static async Task UpsertAsync<T>(AppDbContext db, DbSet<T> set, T[] desired,
        Func<T, int> id, Func<T, string> name) where T : class
    {
        var existing = await set.ToListAsync();
        var byId = existing.ToDictionary(id);
        var byName = existing.ToDictionary(name, StringComparer.Ordinal);
        foreach (var row in desired)
        {
            if (byId.TryGetValue(id(row), out var found))
            {
                if (!string.Equals(name(found), name(row), StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"Lookup {typeof(T).Name} id {id(row)} is '{name(found)}', expected '{name(row)}'. " +
                        "Fixed lookup IDs are load-bearing (filtered indexes); refusing to seed over drift.");
            }
            else if (byName.ContainsKey(name(row)))
            {
                throw new InvalidOperationException(
                    $"Lookup {typeof(T).Name} '{name(row)}' exists with id {id(byName[name(row)])}, expected {id(row)}. " +
                    "Fixed lookup IDs are load-bearing (filtered indexes); refusing to seed over drift.");
            }
            else set.Add(row);
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Atomic demo seed: users, clinics, doctors, receptionist and patients commit
    /// together or not at all, so a crash cannot leave a half-seeded demo that never completes.</summary>
    private static async Task SeedDemoAsync(AppDbContext db, string demoPassword)
    {
        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync() : null;
        var hasher = new PasswordHasher<User>();
        User MakeUser(string name, string email, string phone, int roleId)
        {
            var u = new User { FullName = name, Email = email, Phone = phone };
            u.PasswordHash = hasher.HashPassword(u, demoPassword);
            u.UserRoles.Add(new UserRole { RoleID = roleId });
            return u;
        }

        var admin = MakeUser("مدير المنصة", "admin@ehgezly.local", "01000000001", Lookup.RoleAdmin);
        var patient = MakeUser("عمر حسن", "patient@ehgezly.local", "01000000002", Lookup.RolePatient);
        var reception = MakeUser("نور علي", "reception@ehgezly.local", "01000000003", Lookup.RoleReceptionist);
        db.Users.AddRange(admin, patient, reception);

        var clinics = new[]
        {
            new Clinic { Name = "مركز كير الطبي", Address = "مدينة نصر، القاهرة", Phone = "0226700001" },
            new Clinic { Name = "عيادات إيليت الصحية", Address = "القاهرة الجديدة، القاهرة", Phone = "0226700002" },
            new Clinic { Name = "مركز هورايزون الطبي", Address = "المعادي، القاهرة", Phone = "0226700003" },
            // Demo map pin: documented coordinates of Dr. Adel El-Far's clinics
            // in El-Manzala (from the map project). The other demo clinics
            // deliberately have no pin. Demo data only.
            new Clinic
            {
                Name = "عيادات الدكتور عادل الفار", Address = "المنزلة، الدقهلية", City = "المنزلة",
                Latitude = 31.1679992, Longitude = 31.7977545
            }
        };
        db.Clinics.AddRange(clinics);
        await db.SaveChangesAsync();

        var specs = await db.Specializations.ToDictionaryAsync(s => s.Name, s => s.SpecializationID);
        var doctorSeed = new[]
        {
            ("د. سارة أحمد", "doctor@ehgezly.local", "01000000004", "Cardiology",
                "استشاري أمراض القلب والأوعية الدموية", 0, 450m),
            ("د. أحمد خالد", "ahmed.khaled@ehgezly.local", "01000000005", "Dermatology",
                "استشاري الأمراض الجلدية والليزر", 1, 350m),
            ("د. منى إبراهيم", "mona.ibrahim@ehgezly.local", "01000000006", "Pediatrics",
                "أخصائي طب الأطفال وحديثي الولادة", 0, 300m),
            ("د. يوسف عادل", "youssef.adel@ehgezly.local", "01000000007", "Dentistry",
                "استشاري طب الأسنان التجميلي", 2, 400m),
            ("د. دينا محمد", "dina.mohamed@ehgezly.local", "01000000008", "Neurology",
                "استشاري المخ والأعصاب", 1, 500m),
            ("د. كريم حسن", "karim.hassan@ehgezly.local", "01000000009", "Ophthalmology",
                "استشاري طب وجراحة العيون", 0, 350m)
        };

        var seededDoctors = new List<Doctor>();
        foreach (var (name, email, phone, spec, subtitle, clinicIdx, price) in doctorSeed)
        {
            var user = MakeUser(name, email, phone, Lookup.RoleDoctor);
            var doctor = new Doctor
            {
                User = user, SpecializationID = specs[spec], Subtitle = subtitle
            };
            doctor.DoctorClinics.Add(new DoctorClinic
            {
                Clinic = clinics[clinicIdx],
                ConsultationPrice = price,
                ConsultationDurationMinutes = 30
            });
            seededDoctors.Add(doctor);
            db.Doctors.Add(doctor);
        }
        // The El-Manzala demo clinic is a second clinic for an existing demo
        // doctor (د. يوسف عادل, index 3) so the map has a real bookable pin in
        // demo data without inventing a new account. Demo data only.
        seededDoctors[3].DoctorClinics.Add(new DoctorClinic
        {
            Clinic = clinics[3],
            ConsultationPrice = 400m,
            ConsultationDurationMinutes = 30
        });

        var receptionist = new Receptionist { User = reception };
        receptionist.ClinicReceptionists.Add(new ClinicReceptionist { Clinic = clinics[0] });
        db.Receptionists.Add(receptionist);

        db.Patients.AddRange(
            new Patient { OwnerUser = patient, FullName = "عمر حسن", RelationshipType = "Self", Phone = "01000000002" },
            new Patient { OwnerUser = patient, FullName = "علي عمر", RelationshipType = "Son" });

        await db.SaveChangesAsync();
        if (tx is not null) await tx.CommitAsync();
    }

    /// <summary>
    /// Reconcile DoctorSessions against schedules/exceptions for the next 30 days.
    /// Default-schedule creation (9:00–21:00 daily for assignments without any schedule) is
    /// an explicit opt-in used only by demo/dev seeding — production startup never invents
    /// schedules. Session sync itself respects DoctorSession.IsBookable via SchedulingService.
    /// </summary>
    public static async Task EnsureSessionsAsync(AppDbContext db, bool createDefaultSchedules = false)
    {
        if (createDefaultSchedules)
        {
            var assignments = await db.DoctorClinics.Where(dc => dc.IsActive).ToListAsync();
            foreach (var dc in assignments)
                await SchedulingService.EnsureDefaultSchedulesAsync(db, dc);
        }
        await SchedulingService.SyncSessionsAsync(db, SchedulingService.DefaultDaysAhead);
    }
}
