using System.Text.Json;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public sealed partial class Round5A1PaymentReliabilityTests
{
    [Fact]
    public async Task IndependentFinancialReportMatrix_AndWalSafeFinancialBackupRestore()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        await ConfigureDeposit(db);
        var date = CairoTime.Today.AddDays(4);
        // Book+settle interleaved: Round 8 caps concurrent online holds at 3 (B-30).
        var ids = new List<int>();
        for (var i = 0; i < 8; i++)
        {
            ids.Add(i is 0 or 5 ? await BookCash(db, date, 540 + i * 30) : await BookPending(db, date, 540 + i * 30));
            if (i == 0) await Appointments(db, ReceptionUserId, "Receptionist").PayCash(ids[0]);
            if (i is 0 or 5) continue;
            var service = new PaymentService(db, Gateway(), TimeProvider.System);
            var attempt = await service.CreateCheckoutAsync(ids[i], PatientUserId, $"matrix-{i}");
            if (i == 7)
            {
                var expiry = new TestUtcClock(new DateTimeOffset(DateTime.SpecifyKind(attempt.ExpiresAtUtc.AddSeconds(1), DateTimeKind.Utc)));
                await new PaymentReconciliationService(db, expiry).ApplyAsync(Success(attempt), new AuditService(db, null));
            }
            else await service.SimulateAsync(attempt, new AuditService(db, null));
        }
        await Appointments(db, ReceptionUserId, "Receptionist").PayCash(ids[2]);
        int partial = (await db.Payments.SingleAsync(p => p.AppointmentID == ids[3] && p.PaidAt != null)).PaymentID;
        await AdminPayments(db).Refund(partial, new RefundDto { Amount = 20, IdempotencyKey = "matrix-partial" });
        int full = (await db.Payments.SingleAsync(p => p.AppointmentID == ids[4] && p.PaidAt != null)).PaymentID;
        await AdminPayments(db).Refund(full, new RefundDto { Amount = 50, IdempotencyKey = "matrix-full" });
        Assert.Equal(200, (await Result(await Appointments(db, PatientUserId, "Patient").ChangeStatus(ids[4], new StatusDto { Status = "Cancelled" }))).Status);
        int reserved = (await db.Payments.SingleAsync(p => p.AppointmentID == ids[6] && p.PaidAt != null)).PaymentID;
        await Assert.ThrowsAsync<ApiException>(() => new PaymentRefundService(db, Gateway(new PendingRefundGateway()), TimeProvider.System)
            .RefundAsync(reserved, 30, "matrix-reservation", null, AdminUserId, new AuditService(db, null)));
        // A pending checkout distinct from the reconciliation exception is also in the recovery fixture.
        var pendingId = await BookPending(db, date, 960);
        await new PaymentService(db, Gateway(), TimeProvider.System).CreateCheckoutAsync(pendingId, PatientUserId, "matrix-pending");

        var report = (await Result(await Admin(db).Reports())).Body!.Value;
        // Independently hand-calculated, before reading ledger aggregates: 9 consultation agreements,
        // 1200 captured, 70 refunded, 1130 net, 950 cash, 250 online deposits, 30 reserved.
        Assert.Equal(9, report.GetProperty("totalAppointments").GetInt32());
        Assert.Equal(4_500m, report.GetProperty("consultationValue").GetDecimal());
        Assert.Equal(1_200m, report.GetProperty("grossCapturedFunds").GetDecimal());
        Assert.Equal(70m, report.GetProperty("confirmedRefundedFunds").GetDecimal());
        Assert.Equal(1_130m, report.GetProperty("netCapturedFunds").GetDecimal());
        Assert.Equal(950m, report.GetProperty("cashCollected").GetDecimal());
        Assert.Equal(250m, report.GetProperty("onlineDeposits").GetDecimal());
        Assert.Equal(30m, report.GetProperty("pendingRefundReservations").GetDecimal());
        Assert.Equal(2_870m, report.GetProperty("outstandingClinicBalances").GetDecimal());
        Assert.Equal(1, report.GetProperty("reconciliationExceptions").GetInt32());
        Assert.Equal(1, report.GetProperty("fullyRefundedCancelledCount").GetInt32());
        Assert.Equal(5, report.GetProperty("paidCount").GetInt32());
        var ledger = await db.Payments.Where(p => p.PaidAt != null).ToListAsync();
        Assert.Equal(1_200, ledger.Sum(x => x.Amount));
        Assert.Equal(70, (await db.PaymentRefunds.ToListAsync()).Sum(x => x.Amount));

        var backupPath = file.Path + ".financial-backup.db";
        var restorePath = file.Path + ".financial-restored.db";
        try
        {
            await using var source = new SqliteConnection($"Data Source={file.Path}");
            await source.OpenAsync();
            await using (var destination = new SqliteConnection($"Data Source={backupPath}"))
            {
                await destination.OpenAsync();
                source.BackupDatabase(destination); // SQLite online backup, not a raw copy of live WAL.
            }
            File.Copy(backupPath, restorePath);
            await using var restored = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={restorePath}").Options);
            var restoredReport = (await Result(await Admin(restored).Reports())).Body!.Value;
            Assert.Equal(report.GetRawText(), restoredReport.GetRawText());
            Assert.Equal(await db.PaymentAttempts.CountAsync(), await restored.PaymentAttempts.CountAsync());
            Assert.Equal(await db.PaymentProviderEvents.CountAsync(), await restored.PaymentProviderEvents.CountAsync());
            Assert.Equal(await db.PaymentRefundRequests.CountAsync(), await restored.PaymentRefundRequests.CountAsync());
            Assert.Equal("Unknown", (await restored.PaymentRefundRequests.SingleAsync(r => r.IdempotencyKey == "matrix-reservation")).Status);
            Assert.Equal("Pending", (await restored.PaymentAttempts.SingleAsync(a => a.IdempotencyKey == "matrix-pending")).Status);
            Assert.Equal("RequiresReconciliation", (await restored.PaymentAttempts.SingleAsync(a => a.IdempotencyKey == "matrix-7")).Status);
            Assert.All(await restored.PaymentRefundRequests.Where(r => r.Status == "Refunded").ToListAsync(), r => Assert.NotNull(r.RefundID));
            Assert.Equal("ok", Assert.Single(await restored.Database.SqlQueryRaw<string>("PRAGMA integrity_check").ToListAsync()));
            await using var foreignKeys = restored.Database.GetDbConnection().CreateCommand();
            await restored.Database.OpenConnectionAsync();
            foreignKeys.CommandText = "PRAGMA foreign_key_check";
            await using var reader = await foreignKeys.ExecuteReaderAsync();
            Assert.False(await reader.ReadAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var target in new[] { backupPath, restorePath })
                foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(target + suffix);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task DuplicateRefundResults_ConcurrentIndependentScopesProduceOneLedgerAndIntentSet(int round)
    {
        using var file = new FileTestDb();
        int paymentId;
        await using (var db = file.NewContext())
        {
            var id = await BookCash(db, CairoTime.Today.AddDays(4), 600);
            var service = new PaymentService(db, Gateway(), TimeProvider.System);
            await service.SimulateAsync(await service.CreateCheckoutAsync(id, PatientUserId, $"dup-refund-{round}"), new AuditService(db, null));
            paymentId = (await db.Payments.SingleAsync()).PaymentID;
        }
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = new AppDbContext(file.Options);
            var result = await new PaymentRefundService(db, Gateway(), TimeProvider.System)
                .RefundAsync(paymentId, 20, $"same-refund-{round}", null, AdminUserId, new AuditService(db, null));
            return result.Replayed;
        })).ToArray();
        gate.SetResult();
        var outcomes = await Task.WhenAll(operations);
        Assert.Equal(1, outcomes.Count(x => !x));
        await using var check = file.NewContext();
        Assert.Equal(1, await check.PaymentRefunds.CountAsync());
        Assert.Equal(1, await check.PaymentRefundRequests.CountAsync());
        Assert.Equal(20, (await check.Payments.SingleAsync()).RefundedAmount);
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.Action == AuditActions.PaymentRefundPartial));
        Assert.Equal(3, await check.Notifications.CountAsync()); // booking, payment, refund
        Assert.Equal(3, await check.NotificationOutbox.CountAsync());
    }

    [Fact]
    public async Task DistinctAttemptsBothReportSuccess_PreservesSecondChargeAndTransactionReuseRejected()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        await ConfigureDeposit(db);
        var id = await BookPending(db, CairoTime.Today.AddDays(4), 600);
        var payments = new PaymentService(db, Gateway(), TimeProvider.System);
        var first = await payments.CreateCheckoutAsync(id, PatientUserId, "distinct-first");
        var reconciliation = new PaymentReconciliationService(db, TimeProvider.System);
        await reconciliation.ApplyAsync(Success(first, "failure") with { Type = "Failed" }, new AuditService(db, null));
        var second = await payments.CreateCheckoutAsync(id, PatientUserId, "distinct-second");
        await reconciliation.ApplyAsync(Success(first, "late-success"), new AuditService(db, null));
        var extra = await reconciliation.ApplyAsync(Success(second), new AuditService(db, null));
        // Round 8 (B-44): the late success on the FAILED first attempt went to
        // reconciliation without settling, so the legitimate second checkout settles.
        Assert.Equal("Processed", extra.ProcessingStatus);
        Assert.Equal(1, await db.Payments.CountAsync(x => x.PaidAt != null));
        Assert.Equal(2, await db.PaymentAttempts.CountAsync(x => x.ProviderTransactionReference != null));
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.PaymentOnlineSucceeded));
        Assert.Equal(2, await db.Notifications.CountAsync());
        var reused = await reconciliation.ApplyAsync(Success(second, "reused") with { TransactionReference = Success(first, "late-success").TransactionReference }, new AuditService(db, null));
        // Captured event reusing another attempt's transaction reference: reconciliation (B-15).
        Assert.Equal("RequiresReconciliation", reused.ProcessingStatus);
    }
}
