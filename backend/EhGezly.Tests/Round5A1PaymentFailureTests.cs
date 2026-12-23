using EhGezly.Api.Data;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public sealed partial class Round5A1PaymentReliabilityTests
{
    // Identifier/condition fragments below are exclusively hardcoded InlineData, never input.
#pragma warning disable EF1002
    private static VerifiedPaymentEvent Success(PaymentAttempt attempt, string suffix = "") => new("Simulated",
        $"EVENT-{attempt.Id}-{suffix}", $"TX-{attempt.Id}-{suffix}", attempt.MerchantReference,
        attempt.ProviderOrderReference!, "Succeeded", attempt.AmountMinor, attempt.Currency);

    [Theory]
    [InlineData("AuditLogs", "NEW.Action = 'payment.online_succeeded'")]
    [InlineData("Notifications", "1=1")]
    [InlineData("NotificationOutbox", "1=1")]
    public async Task PaymentFinalizationFailure_RollsBackSettlementKeepsInboxAndRetries(string table, string condition)
    {
        using var t = new FileTestDb();
        int id;
        PaymentAttempt attempt;
        int notifications, outbox;
        await using (var setup = t.NewContext())
        {
            await ConfigureDeposit(setup);
            id = await BookPending(setup, CairoTime.Today.AddDays(4), 600);
            attempt = await new PaymentService(setup, Gateway(), TimeProvider.System).CreateCheckoutAsync(id, PatientUserId, "atomic-payment");
            notifications = await setup.Notifications.CountAsync();
            outbox = await setup.NotificationOutbox.CountAsync();
            await setup.Database.ExecuteSqlRawAsync($"CREATE TRIGGER inject_failure BEFORE INSERT ON {table} WHEN {condition} BEGIN SELECT RAISE(ABORT, 'injected_failure'); END;");
        }
        var incoming = Success(attempt);
        await using (var failing = t.NewContext())
            await Assert.ThrowsAsync<DbUpdateException>(() => new PaymentReconciliationService(failing, TimeProvider.System)
                .ApplyAsync(incoming, new AuditService(failing, null)));
        // Entirely new context proves receipt survived the failed transaction.
        await using (var check = t.NewContext())
        {
            Assert.Equal("Received", (await check.PaymentProviderEvents.SingleAsync()).ProcessingStatus);
            Assert.Equal(0, await check.Payments.CountAsync(p => p.PaidAt != null));
            Assert.Equal(Lookup.Pending, (await check.Appointments.SingleAsync()).BookingStatusID);
            Assert.Equal(notifications, await check.Notifications.CountAsync());
            Assert.Equal(outbox, await check.NotificationOutbox.CountAsync());
            Assert.Equal(0, await check.AuditLogs.CountAsync(a => a.Action == AuditActions.PaymentOnlineSucceeded));
            await check.Database.ExecuteSqlRawAsync("DROP TRIGGER inject_failure;");
        }
        await using (var retry = t.NewContext())
        {
            await new PaymentReconciliationService(retry, TimeProvider.System).ApplyAsync(incoming, new AuditService(retry, null));
            await new PaymentReconciliationService(retry, TimeProvider.System).ApplyAsync(incoming, new AuditService(retry, null));
            Assert.Equal(1, await retry.Payments.CountAsync(p => p.PaidAt != null));
            Assert.Equal(1, await retry.AuditLogs.CountAsync(a => a.Action == AuditActions.PaymentOnlineSucceeded));
            Assert.Equal(notifications + 1, await retry.Notifications.CountAsync());
            Assert.Equal(outbox + 1, await retry.NotificationOutbox.CountAsync());
        }
    }

    [Theory]
    [InlineData("AuditLogs", "NEW.Action = 'payment.refund_partial'")]
    [InlineData("NotificationOutbox", "1=1")]
    public async Task RefundFinalizationFailure_PreservesConfirmedProviderEvidenceAndRecovers(string table, string condition)
    {
        using var t = new FileTestDb();
        int paymentId;
        await using (var setup = t.NewContext())
        {
            var id = await BookCash(setup, CairoTime.Today.AddDays(4), 600);
            var service = new PaymentService(setup, Gateway(), TimeProvider.System);
            await service.SimulateAsync(await service.CreateCheckoutAsync(id, PatientUserId, "refund-atomic-source"), new AuditService(setup, null));
            paymentId = (await setup.Payments.SingleAsync()).PaymentID;
            await setup.Database.ExecuteSqlRawAsync($"CREATE TRIGGER inject_failure BEFORE INSERT ON {table} WHEN {condition} BEGIN SELECT RAISE(ABORT, 'injected_failure'); END;");
        }
        await using (var failing = t.NewContext())
            await Assert.ThrowsAsync<DbUpdateException>(() => new PaymentRefundService(failing, Gateway(), TimeProvider.System)
                .RefundAsync(paymentId, 20m, "atomic-refund", null, AdminUserId, new AuditService(failing, null)));
        await using (var check = t.NewContext())
        {
            Assert.Equal("ProviderConfirmed", (await check.PaymentRefundRequests.SingleAsync()).Status);
            Assert.NotNull((await check.PaymentRefundRequests.SingleAsync()).ProviderRefundReference);
            Assert.Equal(0m, (await check.Payments.SingleAsync()).RefundedAmount);
            Assert.Empty(await check.PaymentRefunds.ToListAsync());
            await check.Database.ExecuteSqlRawAsync("DROP TRIGGER inject_failure;");
        }
        await using (var retry = t.NewContext())
        {
            await new PaymentRefundService(retry, Gateway(), TimeProvider.System)
                .RefundAsync(paymentId, 20m, "atomic-refund", null, AdminUserId, new AuditService(retry, null));
            Assert.Equal(1, await retry.PaymentRefunds.CountAsync());
            Assert.Equal(20m, (await retry.Payments.SingleAsync()).RefundedAmount);
            Assert.Equal(1, await retry.AuditLogs.CountAsync(a => a.Action == AuditActions.PaymentRefundPartial));
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ConcurrentExpiryAndConfirmation_ExactBoundaryPolicy(int offsetMilliseconds)
    {
        using var t = new FileTestDb();
        PaymentAttempt attempt;
        DateTime expires;
        await using (var setup = t.NewContext())
        {
            await ConfigureDeposit(setup);
            var id = await BookPending(setup, CairoTime.Today.AddDays(5), 600);
            attempt = await new PaymentService(setup, Gateway(), TimeProvider.System).CreateCheckoutAsync(id, PatientUserId, "boundary");
            expires = (await setup.Appointments.SingleAsync()).HoldExpiresAt!.Value;
        }
        var clock = new TestUtcClock(new DateTimeOffset(DateTime.SpecifyKind(expires.AddMilliseconds(offsetMilliseconds), DateTimeKind.Utc)));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expiry = Task.Run(async () =>
        {
            await gate.Task;
            await using var db = new AppDbContext(t.Options);
            await SchedulingService.ExpireHoldsAsync(db, clock: clock);
        });
        var success = Task.Run(async () =>
        {
            await gate.Task;
            await using var db = new AppDbContext(t.Options);
            await new PaymentReconciliationService(db, clock).ApplyAsync(Success(attempt), new AuditService(db, null));
        });
        gate.SetResult();
        await Task.WhenAll(expiry, success);
        await using var check = t.NewContext();
        var appointment = await check.Appointments.SingleAsync();
        Assert.Equal(offsetMilliseconds < 0 ? Lookup.Confirmed : Lookup.Cancelled, appointment.BookingStatusID);
        Assert.Equal(offsetMilliseconds < 0 ? 1 : 0, await check.Payments.CountAsync(x => x.PaidAt != null));
        Assert.Equal(offsetMilliseconds < 0 ? "Processed" : "RequiresReconciliation",
            (await check.PaymentProviderEvents.SingleAsync()).ProcessingStatus);
        Assert.Empty(await check.PaymentRefunds.ToListAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ConcurrentRefundReservations_OverCapacityNeverAccepted(int round)
    {
        using var t = new FileTestDb();
        int paymentId;
        await using (var setup = t.NewContext())
        {
            var id = await BookCash(setup, CairoTime.Today.AddDays(4), 600);
            var service = new PaymentService(setup, Gateway(), TimeProvider.System);
            await service.SimulateAsync(await service.CreateCheckoutAsync(id, PatientUserId, $"reserve-source-{round}"), new AuditService(setup, null));
            paymentId = (await setup.Payments.SingleAsync()).PaymentID;
        }
        var gateway = new PendingRefundGateway();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = new AppDbContext(t.Options);
            try
            {
                await new PaymentRefundService(db, Gateway(gateway), TimeProvider.System)
                    .RefundAsync(paymentId, 300m, $"reserve-{round}-{i}", null, AdminUserId, new AuditService(db, null));
                return 200;
            }
            catch (ApiException ex) { return ex.Status; }
        })).ToArray();
        gate.SetResult();
        var statuses = await Task.WhenAll(tasks);
        Assert.Equal(1, statuses.Count(x => x == 503)); // indeterminate/pending, not an HTTP 500
        Assert.Equal(7, statuses.Count(x => x == 400));
        await using var check = t.NewContext();
        Assert.Equal(30_000, await check.PaymentRefundRequests.SumAsync(x => x.AmountMinor));
        Assert.Empty(await check.PaymentRefunds.ToListAsync());
        Assert.Equal(0, (await check.Payments.SingleAsync()).RefundedAmount);
        Assert.Equal("Unknown", (await check.PaymentRefundRequests.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task CashAndOnlineRace_OnlyLegitimateSettlementOrReconciliation(int round)
    {
        using var t = new FileTestDb();
        int id;
        PaymentAttempt attempt;
        await using (var setup = t.NewContext())
        {
            await ConfigureDeposit(setup);
            id = await BookPending(setup, CairoTime.Today.AddDays(4), 600);
            attempt = await new PaymentService(setup, Gateway(), TimeProvider.System).CreateCheckoutAsync(id, PatientUserId, $"cash-race-{round}");
        }
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cash = Task.Run(async () =>
        {
            await gate.Task;
            await using var db = new AppDbContext(t.Options);
            Assert.Equal(200, (await Result(await Appointments(db, ReceptionUserId, "Receptionist").PayCash(id))).Status);
        });
        var online = Task.Run(async () =>
        {
            await gate.Task;
            await using var db = new AppDbContext(t.Options);
            await new PaymentReconciliationService(db, TimeProvider.System).ApplyAsync(Success(attempt), new AuditService(db, null));
        });
        gate.SetResult();
        await Task.WhenAll(cash, online);
        await using var check = t.NewContext();
        var rows = await check.Payments.Where(x => x.PaidAt != null).ToListAsync();
        Assert.Equal(500m, rows.Sum(x => x.Amount));
        Assert.Equal(Lookup.Confirmed, (await check.Appointments.SingleAsync()).BookingStatusID);
        var eventRow = await check.PaymentProviderEvents.SingleAsync();
        if (rows.Count == 1) Assert.Equal("RequiresReconciliation", eventRow.ProcessingStatus);
        else
        {
            Assert.Equal("Processed", eventRow.ProcessingStatus);
            Assert.Contains(rows, x => x.Purpose == PaymentModels.BookingDeposit && x.Amount == 50);
            Assert.Contains(rows, x => x.Purpose == PaymentModels.ClinicBalance && x.Amount == 450);
        }
    }

    [Theory]
    [InlineData("unknown", "unknown_reference")]
    [InlineData("currency", "currency_mismatch")]
    [InlineData("amount", "amount_mismatch")]
    [InlineData("order", "order_reference_mismatch")]
    [InlineData("type", "unknown_event_type")]
    public async Task InvalidProviderEvents_PersistRejectedEvidenceWithoutLedger(string variant, string failure)
    {
        using var t = new FileTestDb();
        await using var db = t.NewContext();
        await ConfigureDeposit(db);
        var id = await BookPending(db, CairoTime.Today.AddDays(4), 600);
        var attempt = await new PaymentService(db, Gateway(), TimeProvider.System).CreateCheckoutAsync(id, PatientUserId, "invalid-source");
        var incoming = Success(attempt);
        incoming = variant switch
        {
            "unknown" => incoming with { MerchantReference = "UNKNOWN" },
            "currency" => incoming with { Currency = "USD" },
            "amount" => incoming with { AmountMinor = 5_001 },
            "order" => incoming with { OrderReference = "WRONG" },
            _ => incoming with { Type = "Unsupported" }
        };
        var result = await new PaymentReconciliationService(db, TimeProvider.System).ApplyAsync(incoming, new AuditService(db, null));
        Assert.Equal("Rejected", result.ProcessingStatus);
        Assert.Equal(failure, result.FailureCode);
        Assert.Equal(0, await db.Payments.CountAsync(x => x.PaidAt != null));
        Assert.Equal(Lookup.Pending, (await db.Appointments.SingleAsync()).BookingStatusID);
    }

    [Fact]
    public async Task AdditionalSuccessfulCharge_AndInconsistentEventReplayAreNotNormalSettlement()
    {
        using var t = new FileTestDb();
        await using var db = t.NewContext();
        await ConfigureDeposit(db);
        var id = await BookPending(db, CairoTime.Today.AddDays(4), 600);
        var service = new PaymentService(db, Gateway(), TimeProvider.System);
        var attempt = await service.CreateCheckoutAsync(id, PatientUserId, "additional-success");
        await service.SimulateAsync(attempt, new AuditService(db, null));
        var result = await new PaymentReconciliationService(db, TimeProvider.System)
            .ApplyAsync(Success(attempt, "additional"), new AuditService(db, null));
        Assert.Equal("RequiresReconciliation", result.ProcessingStatus);
        Assert.Equal(1, await db.Payments.CountAsync(x => x.PaidAt != null));
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == AuditActions.PaymentOnlineSucceeded));
        var conflict = await Assert.ThrowsAsync<ApiException>(() => new PaymentReconciliationService(db, TimeProvider.System)
            .ApplyAsync(Success(attempt, "additional") with { AmountMinor = 1 }, new AuditService(db, null)));
        Assert.Equal(409, conflict.Status);
    }

    private sealed class PendingRefundGateway : IPaymentGateway
    {
        private readonly SimulatedPaymentGateway _normal = new();
        public string Provider => "Simulated";
        public Task<GatewayCheckoutResult> CreateCheckoutAsync(GatewayCheckoutRequest request, CancellationToken ct) => _normal.CreateCheckoutAsync(request, ct);
        public Task<GatewayCheckoutResult> RetrievePaymentAsync(string reference, CancellationToken ct) => _normal.RetrievePaymentAsync(reference, ct);
        public Task<GatewayRefundResult> RequestRefundAsync(GatewayRefundRequest request, CancellationToken ct) => Task.FromResult(new GatewayRefundResult("Pending", null));
        public Task<GatewayRefundResult> RetrieveRefundAsync(string reference, CancellationToken ct) => Task.FromResult(new GatewayRefundResult("Pending", null));
        public Task<VerifiedPaymentEvent> ConfirmSimulationAsync(GatewayCheckoutRequest request, string order, CancellationToken ct) => _normal.ConfirmSimulationAsync(request, order, ct);
    }
#pragma warning restore EF1002
}
