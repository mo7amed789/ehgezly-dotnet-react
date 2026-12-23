using System.Text.Json;
using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public class AuditTests
{
    private static async Task<BookDto> Booking(AppDbContext db, bool online = true) => new()
    {
        SessionID = await db.DoctorSessions.Where(s => s.DoctorID == Doctor1 && s.ClinicID == Clinic1
            && s.SessionDate == CairoTime.Today.AddDays(2)).Select(s => s.SessionID).FirstAsync(),
        StartMinutes = 600, PatientID = PatientSelfId, PaymentMethod = online ? "Online" : "Cash",
        VisitReason = "PRIVATE MEDICAL FREE TEXT"
    };

    private static async Task<int> Book(AppDbContext db, bool online = true)
    {
        var (status, body) = await Result(await Appointments(db, PatientUserId, "Patient").Book(await Booking(db, online)));
        Assert.Equal(200, status);
        return body!.Value.GetProperty("id").GetInt32();
    }

    private static Task RejectAudit(AppDbContext db) => db.Database.ExecuteSqlRawAsync(
        "CREATE TRIGGER reject_audit BEFORE INSERT ON AuditLogs BEGIN SELECT RAISE(ABORT, 'injected audit failure'); END;");

    [Fact]
    public async Task Deactivation_RecordsClaimsActorOnce_AndPreservesHistory()
    {
        using var t = new TestDb();
        var db = t.Db;
        var ctrl = AdminExtras(db);
        ctrl.HttpContext.TraceIdentifier = "audit-test:1";
        Assert.Equal(200, (await Result(await ctrl.SetUserActive(PatientUserId, new ActiveDto { IsActive = false }))).Status);
        var row = await db.AuditLogs.SingleAsync();
        Assert.Equal(AuditActions.UserDeactivated, row.Action);
        Assert.Equal(AdminUserId, row.ActorUserId);
        Assert.Equal("PlatformAdmin", row.ActorRole);
        Assert.Equal(PatientUserId.ToString(), row.EntityId);
        Assert.Equal("audit-test:1", row.CorrelationId);
        Assert.Null(row.IpAddress);
        Assert.False((await db.Users.FindAsync(PatientUserId))!.IsActive);
        // Deactivating the actor does not remove the history either.
        (await db.Users.FindAsync(AdminUserId))!.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task Booking_Payment_Refund_ReplaysAreNotAuditedTwice_MetadataIsSafe()
    {
        using var t = new TestDb();
        var db = t.Db;
        var id = await Book(db);
        var patient = Appointments(db, PatientUserId, "Patient");
        var pay = new PayOnlineDto { IdempotencyKey = "PRIVATE-PAYMENT-KEY" };
        Assert.Equal(200, (await Result(await patient.PayOnline(id, pay))).Status);
        Assert.Equal(200, (await Result(await patient.PayOnline(id, pay))).Status);
        var payment = await db.Payments.SingleAsync(x => x.AppointmentID == id);
        var refund = new RefundDto { Amount = 10, Reason = "PRIVATE REFUND REASON", IdempotencyKey = "PRIVATE-REFUND-KEY" };
        var admin = AdminPayments(db);
        Assert.Equal(200, (await Result(await admin.Refund(payment.PaymentID, refund))).Status);
        Assert.Equal(200, (await Result(await admin.Refund(payment.PaymentID, refund))).Status);
        Assert.Equal(200, (await Result(await admin.Refund(payment.PaymentID,
            new RefundDto { Amount = payment.Amount - 10, IdempotencyKey = "full-refund" }))).Status);
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.AppointmentCreated));
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.PaymentOnlineSucceeded));
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.PaymentRefundPartial));
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.PaymentRefundFull));
        var rows = await db.AuditLogs.ToListAsync();
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(rows));
        var partial = rows.Single(x => x.Action == AuditActions.PaymentRefundPartial);
        using var details = JsonDocument.Parse(partial.DetailsJson!);
        Assert.Equal(10, details.RootElement.GetProperty("amount").GetDecimal());
        Assert.True(details.RootElement.GetProperty("refundId").GetInt32() > 0);
    }

    [Fact]
    public async Task AuditFailure_RollsBackAdminAndBookingMutations()
    {
        using var t = new TestDb();
        var db = t.Db;
        await RejectAudit(db);
        await Assert.ThrowsAsync<DbUpdateException>(() => AdminExtras(db).SetUserActive(PatientUserId,
            new ActiveDto { IsActive = false }));
        db.ChangeTracker.Clear();
        Assert.True((await db.Users.FindAsync(PatientUserId))!.IsActive);
        var before = await db.Appointments.CountAsync();
        var dto = await Booking(db);
        // Round 8: audit failure fails loudly (no ghost booking, no swallowed 409).
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            Appointments(db, PatientUserId, "Patient").Book(dto));
        db.ChangeTracker.Clear();
        Assert.Equal(before, await db.Appointments.CountAsync());
        Assert.Empty(await db.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task AuditFailure_RollsBackPaymentAndRefundIncludingFirstSave()
    {
        using var t = new TestDb();
        var db = t.Db;
        var id = await Book(db);
        await RejectAudit(db);
        await Assert.ThrowsAsync<DbUpdateException>(() => Appointments(db, PatientUserId, "Patient")
            .PayOnline(id, new PayOnlineDto { IdempotencyKey = "rollback-pay" }));
        db.ChangeTracker.Clear();
        Assert.Equal(Lookup.Pending, (await db.Appointments.FindAsync(id))!.BookingStatusID);
        Assert.Equal(Lookup.PayPending, (await db.Payments.SingleAsync(p => p.AppointmentID == id)).PaymentStatusID);
        Assert.False(await db.AuditLogs.AnyAsync(x => x.Action == AuditActions.PaymentOnlineSucceeded));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_audit");
        Assert.Equal(200, (await Result(await Appointments(db, PatientUserId, "Patient")
            .PayOnline(id, new PayOnlineDto { IdempotencyKey = "rollback-pay" }))).Status);
        var payment = await db.Payments.SingleAsync(p => p.AppointmentID == id);
        await RejectAudit(db);
        await Assert.ThrowsAsync<DbUpdateException>(() => AdminPayments(db).Refund(payment.PaymentID,
            new RefundDto { Amount = 10, IdempotencyKey = "rollback-refund" }));
        db.ChangeTracker.Clear();
        Assert.Equal(0m, (await db.Payments.FindAsync(payment.PaymentID))!.RefundedAmount);
        Assert.False(await db.PaymentRefunds.AnyAsync(r => r.PaymentID == payment.PaymentID));
        Assert.False(await db.AuditLogs.AnyAsync(x => x.Action == AuditActions.PaymentRefundPartial));
    }

    [Fact]
    public async Task ExplicitRollbackLeavesNoSuccessAudit()
    {
        using var t = new TestDb();
        var db = t.Db;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await AdminExtras(db).SetUserActive(PatientUserId, new ActiveDto { IsActive = false });
            await tx.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.True((await db.Users.FindAsync(PatientUserId))!.IsActive);
        Assert.Empty(await db.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task ExpiredHold_SystemActor_QuietSweepWritesNothing()
    {
        using var t = new TestDb();
        var db = t.Db;
        var id = await Book(db);
        var held = (await db.Appointments.FindAsync(id))!;
        held.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        held.HoldExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.Equal(1, await SchedulingService.ExpireHoldsAsync(db));
        Assert.Equal(0, await SchedulingService.ExpireHoldsAsync(db));
        var row = await db.AuditLogs.SingleAsync(x => x.Action == AuditActions.AppointmentHoldExpired);
        Assert.Null(row.ActorUserId);
        Assert.Equal("System", row.ActorRole);
        Assert.Equal(Lookup.Cancelled, (await db.Appointments.FindAsync(id))!.BookingStatusID);
    }

    [Fact]
    public async Task AppendOnly_RejectsUpdatesDeletes_HistoryHasNoUserForeignKey()
    {
        using var t = new TestDb();
        var db = t.Db;
        await AdminExtras(db).SetUserActive(PatientUserId, new ActiveDto { IsActive = false });
        var row = await db.AuditLogs.SingleAsync();
        row.Outcome = "Failure";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.AuditLogs.Remove(await db.AuditLogs.SingleAsync());
        Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        db.ChangeTracker.Clear();
        Assert.Equal("Success", (await db.AuditLogs.SingleAsync()).Outcome);
        Assert.Empty(db.Model.FindEntityType(typeof(AuditLog))!.GetForeignKeys());
        // A new disposable actor with no business references can be deleted without losing history.
        var user = new User { FullName = "Audit actor", Email = "audit-actor@example.test", Phone = "01098765432", PasswordHash = "unused" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var controller = As(new AdminExtrasController(db), user.UserID, "PlatformAdmin");
        await controller.SetUserActive(PatientUserId, new ActiveDto { IsActive = true });
        var actorId = user.UserID;
        db.Users.Remove(user);
        await db.SaveChangesAsync();
        Assert.True(await db.AuditLogs.AnyAsync(x => x.ActorUserId == actorId));
    }

    [Fact]
    public void MetadataRejectsSensitiveKeys_FreeText_AndWrongTypes()
    {
        using var t = new TestDb();
        var audit = new AuditService(t.Db, null);
        foreach (var (key, value) in new (string, object)[] {
            ("password", "hello"), ("reason", "medical notes"), ("token", "opaque"),
            ("method", "private-value"), ("appointmentId", "01234567890123456789012345678901"),
            ("amount", "card-value"), ("errorCode", "private-value"), ("isActive", "true"),
            ("date", "patient@example.test") })
            Assert.Throws<ArgumentException>(() => audit.RecordSystem(AuditActions.SessionsSynced,
                "DoctorSession", null, AuditOutcomes.Success, new Dictionary<string, object?> { [key] = value }));
        Assert.Empty(t.Db.ChangeTracker.Entries<AuditLog>());
    }

    [Fact]
    public async Task Filters_Pagination_Ties_Validation()
    {
        using var t = new TestDb();
        var db = t.Db;
        var stamp = DateTime.UtcNow.AddDays(-1);
        var audit = AuditService.ForHttp(db, AdminExtras(db).HttpContext);
        for (var i = 0; i < 105; i++)
        {
            var entry = audit.Record(AuditActions.UserDeactivated, "User", "2", AuditOutcomes.Success);
            entry.OccurredAtUtc = stamp;
        }
        audit.RecordSystem(AuditActions.SessionSyncFailed, "BackgroundJob", "session_sync", AuditOutcomes.Failure);
        await db.SaveChangesAsync();
        var ctrl = As(new AuditLogsController(db), AdminUserId, "PlatformAdmin");
        async Task<(int Status, JsonElement? Body)> List(int? page = null, int? size = null,
            string? from = null, string? to = null, int? actor = null, string? action = null,
            string? type = null, string? id = null, string? outcome = null) =>
            await Result(await ctrl.List(page, size, from, to, actor, action, type, id, outcome));
        var first = (await List()).Body!.Value;
        Assert.Equal(25, first.GetProperty("items").GetArrayLength());
        Assert.Equal(106, first.GetProperty("total").GetInt32());
        var filtered = (await List(size: 100, from: stamp.AddSeconds(-1).ToString("O"), to: stamp.AddSeconds(1).ToString("O"),
            actor: AdminUserId, action: AuditActions.UserDeactivated, type: "User", id: "2", outcome: "Success")).Body!.Value;
        Assert.Equal(105, filtered.GetProperty("total").GetInt32());
        Assert.Equal(105, filtered.GetProperty("items")[0].GetProperty("id").GetInt64());
        Assert.Equal(5, (await List(page: 2, size: 100, action: AuditActions.UserDeactivated)).Body!.Value.GetProperty("items").GetArrayLength()); // audit reads self-audit (B-47), so filter by action for a stable page
        Assert.Empty((await List(page: int.MaxValue)).Body!.Value.GetProperty("items").EnumerateArray());
        Assert.Equal(400, (await List(page: 0)).Status);
        Assert.Equal(400, (await List(size: 101)).Status);
        Assert.Equal(400, (await List(size: 0)).Status);
        Assert.Equal(400, (await List(actor: -1)).Status);
        Assert.Equal(400, (await List(from: "bad-date")).Status);
        Assert.Equal(400, (await List(from: "2027-01-01", to: "2026-01-01")).Status);
        Assert.Equal(400, (await List(outcome: "invalid")).Status);
    }

    [Fact]
    public async Task ConcurrentPaymentAndRefund_OneMutationOneSuccessAudit()
    {
        using var t = new FileTestDb();
        int id;
        using (var db = t.NewContext()) id = await Book(db);
        var payments = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            using var db = new AppDbContext(t.Options);
            return (await Result(await Appointments(db, PatientUserId, "Patient").PayOnline(id,
                new PayOnlineDto { IdempotencyKey = "concurrent-pay" }))).Status;
        })));
        Assert.All(payments, status => Assert.Equal(200, status));
        int paymentId;
        using (var db = t.NewContext()) paymentId = (await db.Payments.SingleAsync(p => p.AppointmentID == id)).PaymentID;
        var refunds = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            using var db = new AppDbContext(t.Options);
            return (await Result(await AdminPayments(db).Refund(paymentId,
                new RefundDto { Amount = 10, IdempotencyKey = "concurrent-refund" }))).Status;
        })));
        Assert.All(refunds, status => Assert.Equal(200, status));
        using var check = t.NewContext();
        Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.Action == AuditActions.PaymentOnlineSucceeded));
        Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.Action == AuditActions.PaymentRefundPartial));
        Assert.Equal(10m, (await check.Payments.FindAsync(paymentId))!.RefundedAmount);
    }
}
