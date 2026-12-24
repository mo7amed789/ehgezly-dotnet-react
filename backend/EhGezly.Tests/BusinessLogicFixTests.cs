using System.Text;
using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>
/// Business-logic/reporting fixes (2026-12-24): capacity races serialized on the
/// DoctorClinic/user row inside the booking transaction, admin CSV report export,
/// patient notification on schedule shrink/session close, manual-session endpoint
/// removal + legacy manual sessions closing under a later day-off, user-scoped
/// payment/refund idempotency keys, family/clinic caps under concurrency, the
/// no-UI endpoint contracts (strikes/resolve/unread-count), and the backup
/// script's restore-check/fail-closed passphrase contract.
/// </summary>
public class BusinessLogicFixTests
{
    private static Task<int> SessionId(AppDbContext db, DateOnly date,
        int doctorId = Doctor1, int clinicId = Clinic1) => db.DoctorSessions
        .Where(s => s.DoctorID == doctorId && s.ClinicID == clinicId &&
                    s.SessionDate == date && s.IsActive)
        .OrderBy(s => s.StartTime).Select(s => s.SessionID).FirstAsync();

    private static async Task<int> BookPatientAsync(AppDbContext db, DateOnly date, int startMinutes,
        int patientId = PatientSelfId, int userId = PatientUserId, string? method = null)
    {
        var sid = await SessionId(db, date);
        var (status, body) = await Result(await Appointments(db, userId, "Patient").Book(new BookDto
        {
            SessionID = sid, StartMinutes = startMinutes, PatientID = patientId,
            PaymentMethod = method
        }));
        Assert.Equal(200, status);
        return body!.Value.GetProperty("id").GetInt32();
    }

    // ---------- 1) capacity races ----------

    [Fact]
    public async Task ConcurrentBookings_MaxPatientsPerDayAcrossTwoSessions_NeverExceeded()
    {
        using var t = new FileTestDb();
        var date = CairoTime.Today.AddDays(3);
        int sid1, sid2;
        await using (var db = t.NewContext())
        {
            var dc = await db.DoctorClinics.SingleAsync(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1);
            dc.MaxPatientsPerDay = 1;
            sid1 = await SessionId(db, date);
            var evening = new DoctorSession
            {
                DoctorID = Doctor1, ClinicID = Clinic1, SessionDate = date,
                StartTime = new TimeOnly(21, 0), EndTime = new TimeOnly(23, 0),
                MaxPatients = 4, IsActive = true, IsBookable = true
            };
            db.DoctorSessions.Add(evening);
            await db.SaveChangesAsync();
            sid2 = evening.SessionID;
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = t.NewContext();
            var ctrl = As(new AppointmentsController(db), ReceptionUserId, "Receptionist");
            var (status, _) = await Result(await ctrl.Book(new BookDto
            {
                SessionID = i % 2 == 0 ? sid1 : sid2,
                StartMinutes = i % 2 == 0 ? 9 * 60 + (i / 2) * 30 : 21 * 60 + (i / 2) * 30,
                WalkInName = $"Cap Race {i}",
                WalkInPhone = $"0111555000{i}"
            }));
            return status;
        })).ToArray();
        gate.SetResult();
        var statuses = await Task.WhenAll(tasks);

        Assert.Equal(1, statuses.Count(s => s == 200));
        Assert.Equal(7, statuses.Count(s => s == 409));
        await using var check = t.NewContext();
        Assert.Equal(1, await check.Appointments.CountAsync(a =>
            a.DoctorID == Doctor1 && a.ClinicID == Clinic1 && a.AppointmentDate == date &&
            Lookup.Occupying.Contains(a.BookingStatusID)));
    }

    [Fact]
    public async Task ConcurrentOnlineHolds_PerUserCap_NeverExceeded()
    {
        using var t = new FileTestDb();
        var date = CairoTime.Today.AddDays(4);
        int sid;
        await using (var db = t.NewContext()) sid = await SessionId(db, date);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = t.NewContext();
            var (status, body) = await Result(await Appointments(db, PatientUserId, "Patient")
                .Book(new BookDto
                {
                    SessionID = sid, StartMinutes = 9 * 60 + i * 30,
                    PatientID = PatientSelfId, PaymentMethod = "Online"
                }));
            return (status, code: body?.TryGetProperty("code", out var c) == true ? c.GetString() : null);
        })).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(3, results.Count(r => r.status == 200));
        Assert.Equal(5, results.Count(r => r.status == 409 && r.code == "too_many_holds"));
        await using var check = t.NewContext();
        Assert.Equal(3, await check.Appointments.CountAsync(a =>
            a.BookedByUserID == PatientUserId && a.BookingStatusID == Lookup.Pending &&
            a.HoldExpiresAt != null && a.HoldExpiresAt > DateTime.UtcNow));
    }

    // ---------- 2) CSV report export ----------

    [Fact]
    public async Task ReportCsv_BomFormulaEscapedNoPii_AndWindowValidated()
    {
        using var t = new TestDb();
        var db = t.Db;
        var clinic = await db.Clinics.SingleAsync(c => c.ClinicID == Clinic1);
        clinic.Name = "=2+5, \"عيادة\"";
        await db.SaveChangesAsync();
        await BookPatientAsync(db, CairoTime.Today.AddDays(2), 10 * 60);
        db.ChangeTracker.Clear();

        var result = await Admin(db).ExportReportsCsv(
            CairoTime.Today.AddDays(-1).ToString("yyyy-MM-dd"),
            CairoTime.Today.AddDays(30).ToString("yyyy-MM-dd"));
        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("text/csv; charset=utf-8", file.ContentType);
        Assert.EndsWith(".csv", file.FileDownloadName);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, file.FileContents.Take(3).ToArray());
        var text = Encoding.UTF8.GetString(file.FileContents);
        Assert.Contains("clinic_id,clinic_name,appointments", text);
        // Formula injection guard + RFC4180 quoting of the dangerous clinic name.
        Assert.Contains("\"'=2+5, \"\"عيادة\"\"\"", text);
        Assert.Contains("الإجمالي", text);
        // No patient PII anywhere in the export.
        var patientName = await db.Patients.Where(p => p.PatientID == PatientSelfId)
            .Select(p => p.FullName).SingleAsync();
        Assert.DoesNotContain(patientName, text);
        // Export is audited.
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == AuditActions.ReportExported));

        var (tooLarge, tooLargeBody) = await Result(await Admin(db).ExportReportsCsv(
            "2026-01-01", "2027-06-01"));
        Assert.Equal(400, tooLarge);
        Assert.Equal("report_window_too_large",
            tooLargeBody!.Value.GetProperty("code").GetString());
        var (reversed, _) = await Result(await Admin(db).ExportReportsCsv(
            "2026-02-01", "2026-01-01"));
        Assert.Equal(400, reversed);
        var (invalid, _) = await Result(await Admin(db).ExportReportsCsv("01/02/2026", null));
        Assert.Equal(400, invalid);
    }

    [Fact]
    public void CsvTextField_EscapesFormulasAndQuotes()
    {
        Assert.Equal("'=SUM(A1:A2)", CsvExport.TextField("=SUM(A1:A2)"));
        Assert.Equal("'  +cmd", CsvExport.TextField("  +cmd"));
        Assert.Equal("'-2+3", CsvExport.TextField("-2+3"));
        Assert.Equal("'@mention", CsvExport.TextField("@mention"));
        Assert.Equal("\"a,\"\"b\"\"\"", CsvExport.TextField("a,\"b\""));
        Assert.Equal("عيادة النور", CsvExport.TextField("عيادة النور"));
        Assert.Equal("", CsvExport.TextField(null));
    }

    // ---------- 3) shrink/close notifications ----------

    [Fact]
    public async Task ScheduleShrink_NotifiesOnlyAffectedBooking_ExactlyOnce()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(2);
        var lateId = await BookPatientAsync(db, date, 20 * 60 + 30); // ends 21:00
        var earlyId = await BookPatientAsync(db, date, 10 * 60, PatientSonId);
        db.ChangeTracker.Clear();

        var schedule = await db.DoctorSchedules.SingleAsync(s =>
            s.DoctorID == Doctor1 && s.ClinicID == Clinic1 &&
            s.DayOfWeek == (byte)date.DayOfWeek && s.IsActive);
        var (status, _) = await Result(await AdminSchedules(db).UpdateSchedule(schedule.ScheduleID,
            new ScheduleDto
            {
                DoctorID = Doctor1, ClinicID = Clinic1, DayOfWeek = (int)date.DayOfWeek,
                StartTime = "09:00", EndTime = "20:00", SlotDurationMinutes = 30
            }));
        Assert.Equal(200, status);

        var notes = await db.Notifications.AsNoTracking()
            .Where(n => n.Title == SchedulingService.SessionChangeTitle).ToListAsync();
        var note = Assert.Single(notes);
        Assert.Equal(lateId, note.RelatedAppointmentID);
        Assert.Equal(PatientUserId, note.UserID);
        Assert.DoesNotContain(notes, n => n.RelatedAppointmentID == earlyId);

        // Repeated sync with the same state adds nothing.
        await SchedulingService.SyncSessionsAsync(db);
        Assert.Equal(1, await db.Notifications.CountAsync(
            n => n.Title == SchedulingService.SessionChangeTitle));
        // The booking itself is honoured, never auto-cancelled.
        Assert.Equal(Lookup.Confirmed, await db.Appointments
            .Where(a => a.AppointmentID == lateId).Select(a => a.BookingStatusID).SingleAsync());
    }

    [Fact]
    public async Task AdminCloseSession_NotifiesOnce_AndReportsCount()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(2);
        var apptId = await BookPatientAsync(db, date, 11 * 60);
        var sid = await SessionId(db, date);
        db.ChangeTracker.Clear();

        var (status, body) = await Result(await Admin(db).CloseSession(sid));
        Assert.Equal(200, status);
        Assert.Equal(1, body!.Value.GetProperty("bookedCount").GetInt32());
        Assert.Equal(1, body.Value.GetProperty("notifiedCount").GetInt32());
        var note = await db.Notifications.AsNoTracking().SingleAsync(
            n => n.Title == SchedulingService.SessionChangeTitle);
        Assert.Equal(apptId, note.RelatedAppointmentID);

        var (_, again) = await Result(await Admin(db).CloseSession(sid));
        Assert.Equal(0, again!.Value.GetProperty("notifiedCount").GetInt32());
        Assert.Equal(1, await db.Notifications.CountAsync(
            n => n.Title == SchedulingService.SessionChangeTitle));
    }

    // ---------- 4) manual sessions ----------

    [Fact]
    public void ManualSessionCreateEndpoint_IsGone()
    {
        var methods = typeof(AdminController).GetMethods()
            .Where(m => m.DeclaringType == typeof(AdminController)).ToList();
        Assert.DoesNotContain(methods, m => m.Name == "AddSession");
        Assert.DoesNotContain(methods, m => m.GetCustomAttributes(typeof(HttpPostAttribute), false)
            .Cast<HttpPostAttribute>().Any(a => a.Template == "sessions"));
    }

    [Fact]
    public async Task LegacyManualSession_ClosesUnderLaterDayOff_Notifies_AndReopens()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(3);
        var manual = new DoctorSession
        {
            DoctorID = Doctor1, ClinicID = Clinic1, SessionDate = date,
            StartTime = new TimeOnly(21, 0), EndTime = new TimeOnly(23, 0),
            MaxPatients = 4, IsActive = true, IsBookable = true // ScheduleID null = legacy manual
        };
        db.DoctorSessions.Add(manual);
        await db.SaveChangesAsync();
        var (bookStatus, _) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto
            {
                SessionID = manual.SessionID, StartMinutes = 21 * 60, PatientID = PatientSelfId
            }));
        Assert.Equal(200, bookStatus);
        db.ChangeTracker.Clear();

        var (status, body) = await Result(await AdminSchedules(db).AddException(
            new ScheduleExceptionDto
            {
                DoctorID = Doctor1, ClinicID = Clinic1,
                Date = date.ToString("yyyy-MM-dd"), IsAvailable = false, Reason = "إجازة"
            }));
        Assert.Equal(200, status);
        Assert.False(await db.DoctorSessions.AsNoTracking()
            .Where(s => s.SessionID == manual.SessionID).Select(s => s.IsBookable).SingleAsync());
        Assert.Equal(1, await db.Notifications.CountAsync(
            n => n.Title == SchedulingService.SessionChangeTitle));

        var exId = body!.Value.GetProperty("exception").GetProperty("exceptionId").GetInt32();
        var (del, _) = await Result(await AdminSchedules(db).DeleteException(exId));
        Assert.Equal(200, del);
        Assert.True(await db.DoctorSessions.AsNoTracking()
            .Where(s => s.SessionID == manual.SessionID).Select(s => s.IsBookable).SingleAsync());
    }

    // ---------- 5) user-scoped idempotency + caps ----------

    [Fact]
    public async Task CheckoutIdempotencyKey_IsScopedPerUser()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(5);
        var mine = await BookPatientAsync(db, date, 10 * 60);

        var other = new User
        {
            FullName = "مريض آخر", Email = "other@example.test", Phone = "01000007777",
            NormalizedEmail = "other@example.test", NormalizedPhone = "01000007777",
            PasswordHash = "x", SecurityStamp = "stamp"
        };
        db.Users.Add(other);
        await db.SaveChangesAsync();
        var otherPatient = new Patient
        {
            OwnerUserID = other.UserID, FullName = "مريض آخر", RelationshipType = "Self"
        };
        db.Patients.Add(otherPatient);
        await db.SaveChangesAsync();
        var otherPatientId = otherPatient.PatientID;
        var theirs = await BookPatientAsync(db, date, 11 * 60, otherPatientId, other.UserID);
        db.ChangeTracker.Clear();

        var service = new PaymentService(db, TestGateways(), TimeProvider.System);
        var first = await service.CreateCheckoutAsync(mine, PatientUserId, "shared-key-123");
        // Same client key, different user + appointment: an independent checkout,
        // not a conflict and not a replay of the first patient's attempt.
        var second = await service.CreateCheckoutAsync(theirs, other.UserID, "shared-key-123");
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal($"u{PatientUserId}:shared-key-123", first.IdempotencyKey);
        Assert.Equal($"u{other.UserID}:shared-key-123", second.IdempotencyKey);
        // Same user + same key still replays the same attempt.
        var replay = await service.CreateCheckoutAsync(mine, PatientUserId, "shared-key-123");
        Assert.Equal(first.Id, replay.Id);
    }

    [Fact]
    public async Task RefundIdempotencyKey_IsScopedPerAdmin()
    {
        using var t = new TestDb();
        var db = t.Db;
        var apptId = await BookPatientAsync(db, CairoTime.Today.AddDays(6), 10 * 60);
        var payment = new Payment
        {
            AppointmentID = apptId, PaymentMethodID = Lookup.MethodCash,
            PaymentStatusID = Lookup.PayPaid, Amount = 100m, PaidAt = DateTime.UtcNow,
            Purpose = PaymentModels.FullPayment
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Second admin must be a real user: ActorUserId is an FK (merge round).
        var secondAdmin = new User
        {
            FullName = "أدمن ثانٍ", Email = "admin2@test.local", Phone = "01000000101",
            PasswordHash = "x", IsActive = true,
        };
        secondAdmin.UserRoles.Add(new UserRole { RoleID = Lookup.RoleAdmin });
        db.Users.Add(secondAdmin);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new PaymentRefundService(db, TestGateways(), TimeProvider.System);
        var audit = new AuditService(db, null);
        var first = await service.RefundAsync(payment.PaymentID, 10m, "shared-refund-key",
            null, AdminUserId, audit);
        Assert.False(first.Replayed);
        // A different admin reusing the same client key performs a NEW refund.
        var second = await service.RefundAsync(payment.PaymentID, 10m, "shared-refund-key",
            null, secondAdmin.UserID, audit);
        Assert.False(second.Replayed);
        // The original admin replaying the same key is a replay, no third refund.
        var replay = await service.RefundAsync(payment.PaymentID, 10m, "shared-refund-key",
            null, AdminUserId, audit);
        Assert.True(replay.Replayed);
        Assert.Equal(20m, await db.Payments.AsNoTracking()
            .Where(p => p.PaymentID == payment.PaymentID).Select(p => p.RefundedAmount).SingleAsync());
        Assert.Equal(2, await db.PaymentRefunds.CountAsync(r => r.PaymentID == payment.PaymentID));
    }

    [Fact]
    public async Task ConcurrentFamilyAdds_NeverExceedCap()
    {
        using var t = new FileTestDb();
        await using (var db = t.NewContext())
        {
            for (var i = 0; i < 17; i++)
                db.Patients.Add(new Patient
                {
                    OwnerUserID = PatientUserId, FullName = $"قريب {i}",
                    RelationshipType = "Brother", IsActive = true
                });
            await db.SaveChangesAsync(); // seeded self+son + 17 = 19 of 20
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = t.NewContext();
            var ctrl = As(new PortalController(db), PatientUserId, "Patient");
            var (status, _) = await Result(await ctrl.AddFamily(new FamilyMemberDto
            {
                FullName = $"جديد {i}", RelationshipType = "Sister"
            }));
            return status;
        })).ToArray();
        gate.SetResult();
        var statuses = await Task.WhenAll(tasks);

        Assert.Equal(1, statuses.Count(s => s == 200));
        Assert.Equal(5, statuses.Count(s => s == 409));
        await using var check = t.NewContext();
        Assert.Equal(20, await check.Patients.CountAsync(
            p => p.OwnerUserID == PatientUserId && p.IsActive));
    }

    [Fact]
    public async Task ConcurrentDoctorClinicCreates_NeverExceedCap()
    {
        using var t = new FileTestDb();
        await using (var db = t.NewContext())
        {
            for (var i = 0; i < 8; i++)
            {
                var clinic = new Clinic { Name = $"عيادة {i}", Address = "القاهرة", IsActive = true };
                db.Clinics.Add(clinic);
                await db.SaveChangesAsync();
                db.DoctorClinics.Add(new DoctorClinic
                {
                    DoctorID = Doctor1, ClinicID = clinic.ClinicID,
                    ConsultationPrice = 300, ConsultationDurationMinutes = 30, IsActive = true
                });
            }
            await db.SaveChangesAsync(); // seeded 1 + 8 = 9 of 10
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = t.NewContext();
            var ctrl = As(new DoctorClinicsController(db), DoctorUserId, "Doctor");
            var (status, _) = await Result(await ctrl.Create(new MyClinicDto
            {
                Name = $"عيادة جديدة {i}", Address = $"شارع {i}", Price = 300, DurationMinutes = 30
            }));
            return status;
        })).ToArray();
        gate.SetResult();
        var statuses = await Task.WhenAll(tasks);

        Assert.Equal(1, statuses.Count(s => s == 201));
        Assert.Equal(3, statuses.Count(s => s == 409));
        await using var check = t.NewContext();
        Assert.Equal(DoctorClinicsController.MaxClinicsPerDoctor,
            await check.DoctorClinics.CountAsync(dc => dc.DoctorID == Doctor1));
    }

    // ---------- 6) no-UI endpoint contracts ----------

    [Fact]
    public async Task NoUiEndpoints_StrikesResolveUnreadCount_ContractsHold()
    {
        using var t = new TestDb();
        var db = t.Db;
        var apptId = await BookPatientAsync(db, CairoTime.Today.AddDays(7), 10 * 60);
        var strike = new NoShowStrike
        {
            UserID = PatientUserId, PatientID = PatientSelfId, AppointmentID = apptId,
            Kind = NoShowStrikeKinds.NoShow, Points = 2,
            CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddDays(90)
        };
        db.NoShowStrikes.Add(strike);
        var attempt = new PaymentAttempt
        {
            AppointmentID = apptId, MerchantReference = "EHG-test-resolve",
            IdempotencyKey = "u2:resolve-test", AmountMinor = 10000,
            Status = "RequiresReconciliation", ReconciliationStatus = "PendingReview",
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(15)
        };
        db.PaymentAttempts.Add(attempt);
        db.Notifications.Add(new Notification
        {
            UserID = PatientUserId, Title = "t", Body = "b", IsRead = false
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var (listStatus, list) = await Result(await AdminExtras(db).NoShowStrikes(PatientUserId));
        Assert.Equal(200, listStatus);
        var row = Assert.Single(list!.Value.EnumerateArray().ToList());
        Assert.Equal(strike.Id, row.GetProperty("id").GetInt32());
        Assert.Equal(2, row.GetProperty("points").GetInt32());
        Assert.Equal(System.Text.Json.JsonValueKind.Null,
            row.GetProperty("revokedAtUtc").ValueKind);

        var (revokeStatus, revoked) = await Result(await AdminExtras(db)
            .RevokeStrike(strike.Id, new RevokeStrikeDto { Reason = "عذر موثق" }));
        Assert.Equal(200, revokeStatus);
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null,
            revoked!.Value.GetProperty("revokedAtUtc").ValueKind);
        // Idempotent replay.
        var (againStatus, _) = await Result(await AdminExtras(db)
            .RevokeStrike(strike.Id, new RevokeStrikeDto { Reason = "تكرار" }));
        Assert.Equal(200, againStatus);
        var (missingStatus, missing) = await Result(await AdminExtras(db)
            .RevokeStrike(999999, new RevokeStrikeDto { Reason = "غير موجود" }));
        Assert.Equal(404, missingStatus);
        Assert.Equal("no_show_strike_not_found", missing!.Value.GetProperty("error").GetString());

        var portal = As(new PortalController(db), PatientUserId, "Patient");
        var (countStatus, count) = await Result(await portal.UnreadCount());
        Assert.Equal(200, countStatus);
        Assert.True(count!.Value.GetProperty("count").GetInt32() >= 1);

        var (resolveStatus, resolved) = await Result(await AdminPayments(db)
            .ResolveReconciliation(attempt.Id, new ResolveReconciliationDto()));
        Assert.Equal(200, resolveStatus);
        Assert.Equal("Failed", resolved!.Value.GetProperty("status").GetString());
        Assert.False(resolved.Value.GetProperty("replayed").GetBoolean());
        var (_, replayed) = await Result(await AdminPayments(db)
            .ResolveReconciliation(attempt.Id, new ResolveReconciliationDto()));
        Assert.True(replayed!.Value.GetProperty("replayed").GetBoolean());
        var (notFound, _) = await Result(await AdminPayments(db)
            .ResolveReconciliation(999999, new ResolveReconciliationDto()));
        Assert.Equal(404, notFound);
        var stored = await db.PaymentAttempts.AsNoTracking().SingleAsync(a => a.Id == attempt.Id);
        Assert.Equal("Failed", stored.Status);
        Assert.Equal("admin_resolved", stored.FailureCode);
        Assert.Equal("Clear", stored.ReconciliationStatus);
    }

    // ---------- 7) backup script contract ----------

    [Fact]
    public void BackupScript_RestoreCheckAndEnvOnlyPassphrase_FailClosed()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? script = null;
        while (dir is not null && script is null)
        {
            var candidate = Path.Combine(dir.FullName, "scripts", "backup-db.ps1");
            if (File.Exists(candidate)) script = candidate;
            dir = dir.Parent;
        }
        Assert.NotNull(script);
        var text = File.ReadAllText(script!);
        // Restore-check runs by default and can only be skipped explicitly.
        Assert.Contains("restore-test", text);
        Assert.Contains("SkipRestoreCheck", text);
        Assert.Contains("restore_check_failed", text);
        // Passphrase comes from the environment only: no parameter for it, and
        // missing/short passphrase refuses instead of writing plaintext.
        Assert.Contains("EHGEZLY_BACKUP_PASSPHRASE", text);
        Assert.DoesNotContain("$Passphrase", text);
        Assert.Contains("refusing to write a PLAINTEXT backup", text);
        Assert.Contains("AllowPlaintext", text);
    }
}
