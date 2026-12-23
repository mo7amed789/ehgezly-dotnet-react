using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Data;

/// Development seed data. Demo accounts are DEV-ONLY (documented in README_AR.md);
/// disable DemoMode and remove these accounts before any real deployment.
public static class Seed
{
    public const string DemoPassword = "Ehgezly@123";

    public static async Task RunAsync(AppDbContext db, bool includeDemoData = true)
    {
        // Schema is owned exclusively by EF Core migrations (Round 3 Task C). This method only
        // inserts reference/demo data and is idempotent; it never creates or alters tables.

        if (!await db.Roles.AnyAsync())
        {
            db.Genders.AddRange(
                new Gender { GenderID = 1, GenderName = "Male" },
                new Gender { GenderID = 2, GenderName = "Female" });
            db.Roles.AddRange(
                new Role { RoleID = Lookup.RoleAdmin, RoleName = "PlatformAdmin" },
                new Role { RoleID = Lookup.RoleDoctor, RoleName = "Doctor" },
                new Role { RoleID = Lookup.RolePatient, RoleName = "Patient" },
                new Role { RoleID = Lookup.RoleReceptionist, RoleName = "Receptionist" });
            db.BookingStatuses.AddRange(
                new BookingStatus { BookingStatusID = 1, StatusName = "Pending", SortOrder = 1 },
                new BookingStatus { BookingStatusID = 2, StatusName = "Confirmed", SortOrder = 2 },
                new BookingStatus { BookingStatusID = 3, StatusName = "CheckedIn", SortOrder = 3 },
                new BookingStatus { BookingStatusID = 4, StatusName = "InConsultation", SortOrder = 4 },
                new BookingStatus { BookingStatusID = 5, StatusName = "Completed", SortOrder = 5 },
                new BookingStatus { BookingStatusID = 6, StatusName = "Cancelled", SortOrder = 6 },
                new BookingStatus { BookingStatusID = 7, StatusName = "NoShow", SortOrder = 7 },
                new BookingStatus { BookingStatusID = 8, StatusName = "Rescheduled", SortOrder = 8 });
            db.PaymentStatuses.AddRange(
                new PaymentStatus { PaymentStatusID = 1, StatusName = "Pending" },
                new PaymentStatus { PaymentStatusID = 2, StatusName = "Paid" },
                new PaymentStatus { PaymentStatusID = 3, StatusName = "Failed" },
                new PaymentStatus { PaymentStatusID = 4, StatusName = "Cancelled" },
                new PaymentStatus { PaymentStatusID = 5, StatusName = "Refunded" },
                new PaymentStatus { PaymentStatusID = 6, StatusName = "PartiallyRefunded" });
            db.PaymentMethods.AddRange(
                new PaymentMethod { PaymentMethodID = 1, MethodName = "Cash" },
                new PaymentMethod { PaymentMethodID = 2, MethodName = "Card" },
                new PaymentMethod { PaymentMethodID = 3, MethodName = "Online" });
            db.Specializations.AddRange(
                new Specialization { Name = "Cardiology" },
                new Specialization { Name = "Dermatology" },
                new Specialization { Name = "Dentistry" },
                new Specialization { Name = "Neurology" },
                new Specialization { Name = "Pediatrics" },
                new Specialization { Name = "Ophthalmology" });
            await db.SaveChangesAsync();
        }

        if (includeDemoData && !await db.Users.AnyAsync())
        {
            var hasher = new PasswordHasher<User>();
            User MakeUser(string name, string email, string phone, int roleId)
            {
                var u = new User { FullName = name, Email = email, Phone = phone };
                u.PasswordHash = hasher.HashPassword(u, DemoPassword);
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
                new Clinic { Name = "مركز هورايزون الطبي", Address = "المعادي، القاهرة", Phone = "0226700003" }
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

            foreach (var (name, email, phone, spec, subtitle, clinicIdx, price) in doctorSeed)
            {
                var user = MakeUser(name, email, phone, Lookup.RoleDoctor);
                var doctor = new Doctor
                {
                    User = user, SpecializationID = specs[spec], Subtitle = subtitle
                };
                doctor.DoctorClinics.Add(new DoctorClinic
                {
                    ClinicID = clinics[clinicIdx].ClinicID,
                    ConsultationPrice = price,
                    ConsultationDurationMinutes = 30
                });
                db.Doctors.Add(doctor);
            }

            var receptionist = new Receptionist { User = reception };
            receptionist.ClinicReceptionists.Add(new ClinicReceptionist
            {
                ClinicID = clinics[0].ClinicID
            });
            db.Receptionists.Add(receptionist);

            db.Patients.AddRange(
                new Patient { OwnerUser = patient, FullName = "عمر حسن", RelationshipType = "Self", Phone = "01000000002" },
                new Patient { OwnerUser = patient, FullName = "علي عمر", RelationshipType = "Son" });

            await db.SaveChangesAsync();
        }

        await EnsureSessionsAsync(db);
    }

    /// <summary>
    /// Ensure every active doctor-clinic assignment has its weekly schedule (9:00–21:00
    /// every day when none exists) and reconcile DoctorSessions against schedules and
    /// exceptions for the next 30 days (idempotent; runs on each startup).
    /// </summary>
    public static async Task EnsureSessionsAsync(AppDbContext db)
    {
        var assignments = await db.DoctorClinics.Where(dc => dc.IsActive).ToListAsync();
        foreach (var dc in assignments)
            await SchedulingService.EnsureDefaultSchedulesAsync(db, dc);
        await SchedulingService.SyncSessionsAsync(db, SchedulingService.DefaultDaysAhead);
    }
}
