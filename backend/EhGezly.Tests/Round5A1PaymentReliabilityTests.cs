using System.Reflection;
using System.Text.Json;
using EhGezly.Api.Controllers;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

/// <summary>
/// Round 5A.1 evidence against independent file-backed SQLite connections. These tests assert
/// persisted ledger, attempt, inbox, audit, notification and appointment state, not only response
/// status codes.
/// </summary>
public sealed partial class Round5A1PaymentReliabilityTests
{
    private static PaymentGatewayResolver Gateway(IPaymentGateway? gateway = null) =>
        new(gateway ?? new SimulatedPaymentGateway(), Options.Create(new PaymentGatewayOptions()));

    private static async Task<int> SessionId(AppDbContext db, DateOnly date) => await db.DoctorSessions
        .Where(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1 && x.SessionDate == date && x.IsActive)
        .Select(x => x.SessionID).FirstAsync();

    private static async Task ConfigureDeposit(AppDbContext db, long amount = 5_000)
    {
        (await db.DoctorClinics.SingleAsync(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1)).ConsultationPrice = 500m;
        db.ClinicPaymentPolicies.Add(new ClinicPaymentPolicy
        {
            ClinicID = Clinic1, CollectionModel = PaymentModels.Deposit,
            DepositCalculationType = "FixedAmount", FixedDepositMinor = amount,
            Currency = "EGP", CashBookingEnabled = true, OnlineBookingEnabled = true, Version = 1
        });
        await db.SaveChangesAsync();
    }

    private static async Task<int> BookPending(AppDbContext db, DateOnly date, int startMinutes)
    {
        var (status, body) = await Result(await Appointments(db, PatientUserId, "Patient").Book(new BookDto
        {
            SessionID = await SessionId(db, date), StartMinutes = startMinutes,
            PatientID = PatientSelfId, PaymentMethod = "Online"
        }));
        Assert.Equal(200, status);
        return body!.Value.GetProperty("id").GetInt32();
    }

    private static async Task<int> BookCash(AppDbContext db, DateOnly date, int startMinutes)
    {
        var (status, body) = await Result(await Appointments(db, PatientUserId, "Patient").Book(new BookDto
        {
            SessionID = await SessionId(db, date), StartMinutes = startMinutes,
            PatientID = PatientSelfId, PaymentMethod = "Cash"
        }));
        Assert.Equal(200, status);
        return body!.Value.GetProperty("id").GetInt32();
    }

    [Fact]
    public async Task DepositLifecycle_PersistsSnapshotBalanceAndIdempotentReplays()
    {
        using var t = new FileTestDb();
        await using var setup = t.NewContext();
        await ConfigureDeposit(setup);
        var id = await BookPending(setup, CairoTime.Today.AddDays(6), 10 * 60);
        var initial = await setup.Appointments.Include(x => x.FinancialTerms).Include(x => x.Payments)
            .SingleAsync(x => x.AppointmentID == id);
        Assert.Equal(Lookup.Pending, initial.BookingStatusID);
        Assert.Equal(50_000, initial.FinancialTerms!.ConsultationAmountMinor);
        Assert.Equal(5_000, initial.FinancialTerms.RequiredOnlineAmountMinor);
        Assert.InRange(initial.HoldExpiresAt!.Value - DateTime.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16));
        Assert.DoesNotContain(initial.Payments, x => x.PaymentStatusID == Lookup.PayPaid);

        var attempt = await new PaymentService(setup, Gateway(), TimeProvider.System)
            .CreateCheckoutAsync(id, PatientUserId, "lifecycle-deposit");
        await new PaymentService(setup, Gateway(), TimeProvider.System)
            .SimulateAsync(attempt, new AuditService(setup, null));
        setup.ChangeTracker.Clear();
        var paid = await setup.Appointments.Include(x => x.FinancialTerms).Include(x => x.Payments)
            .SingleAsync(x => x.AppointmentID == id);
        var deposit = PaymentFinancials.Summary(paid);
        Assert.Equal(Lookup.Confirmed, paid.BookingStatusID);
        Assert.Equal(5_000, deposit.GrossCapturedMinor);
        Assert.Equal(45_000, deposit.OutstandingBalanceMinor);
        Assert.Equal("PartiallyPaid", deposit.FinancialStatus);
        Assert.Single(paid.Payments, x => x.PaymentStatusID == Lookup.PayPaid);
        Assert.Equal(1, await setup.AuditLogs.CountAsync(x => x.Action == AuditActions.PaymentOnlineSucceeded));
        var notificationCount = await setup.Notifications.CountAsync(x => x.RelatedAppointmentID == id);
        var outboxCount = await setup.NotificationOutbox.CountAsync(x => x.RecipientUserID == PatientUserId);

        // Replaying the same normalized event has no second ledger, audit or notification.
        var eventRow = await setup.PaymentProviderEvents.SingleAsync();
        var replay = new VerifiedPaymentEvent(eventRow.Provider, eventRow.ProviderEventReference,
            eventRow.ProviderTransactionReference, eventRow.MerchantReference, eventRow.ProviderOrderReference,
            eventRow.EventType, eventRow.AmountMinor, eventRow.Currency);
        await new PaymentReconciliationService(setup, TimeProvider.System)
            .ApplyAsync(replay, new AuditService(setup, null));
        Assert.Equal(1, await setup.Payments.CountAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid));
        Assert.Equal(notificationCount, await setup.Notifications.CountAsync(x => x.RelatedAppointmentID == id));
        Assert.Equal(outboxCount, await setup.NotificationOutbox.CountAsync(x => x.RecipientUserID == PatientUserId));

        var (cashStatus, cashBody) = await Result(await Appointments(setup, ReceptionUserId, "Receptionist").PayCash(id));
        Assert.Equal(200, cashStatus);
        Assert.Equal(0, cashBody!.Value.GetProperty("financial").GetProperty("outstandingBalanceMinor").GetInt64());
        Assert.Equal(50_000, PaymentFinancials.Summary(await setup.Appointments.Include(x => x.FinancialTerms)
            .Include(x => x.Payments).SingleAsync(x => x.AppointmentID == id)).GrossCapturedMinor);
        Assert.Equal(2, await setup.Payments.CountAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid));
        Assert.Equal(1, await setup.Payments.CountAsync(x => x.AppointmentID == id && x.Purpose == PaymentModels.ClinicBalance));
        // Round 8 (B-33): settled PayCash replay is idempotent 200.
        Assert.Equal(200, (await Result(await Appointments(setup, ReceptionUserId, "Receptionist").PayCash(id))).Status);
    }

    [Fact]
    public async Task ImmutableTermsRemainCollectibleAfterPolicyAndPriceChanges()
    {
        using var t = new TestDb();
        var db = t.Db;
        await ConfigureDeposit(db);
        var first = await Result(await Appointments(db, PatientUserId, "Patient").Book(new BookDto
        {
            SessionID = await SessionId(db, CairoTime.Today.AddDays(7)), StartMinutes = 10 * 60,
            PatientID = PatientSelfId, PaymentMethod = "Online"
        }));
        var firstId = first.Body!.Value.GetProperty("id").GetInt32();
        var assignment = await db.DoctorClinics.SingleAsync(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1);
        assignment.ConsultationPrice = 700m;
        await new ClinicPaymentPolicyService(db).CreateAsync(Clinic1,
            new PaymentPolicyInput(PaymentModels.Deposit, "FixedAmount", 10_000, "EGP", true, true),
            new AuditService(db, null));
        var second = await Result(await Appointments(db, PatientUserId, "Patient").Book(new BookDto
        {
            SessionID = await SessionId(db, CairoTime.Today.AddDays(7)), StartMinutes = 11 * 60,
            PatientID = PatientSonId, PaymentMethod = "Online"
        }));
        var secondId = second.Body!.Value.GetProperty("id").GetInt32();
        var oldTerms = await db.AppointmentFinancialTerms.SingleAsync(x => x.AppointmentID == firstId);
        var newTerms = await db.AppointmentFinancialTerms.SingleAsync(x => x.AppointmentID == secondId);
        Assert.Equal(50_000, oldTerms.ConsultationAmountMinor);
        Assert.Equal(5_000, oldTerms.RequiredOnlineAmountMinor);
        Assert.Equal(70_000, newTerms.ConsultationAmountMinor);
        Assert.Equal(10_000, newTerms.RequiredOnlineAmountMinor);

        var attempt = await new PaymentService(db, Gateway(), TimeProvider.System)
            .CreateCheckoutAsync(firstId, PatientUserId, "old-terms");
        await new PaymentService(db, Gateway(), TimeProvider.System).SimulateAsync(attempt, new AuditService(db, null));
        var old = await db.Appointments.Include(x => x.FinancialTerms).Include(x => x.Payments)
            .SingleAsync(x => x.AppointmentID == firstId);
        Assert.Equal(45_000, PaymentFinancials.Summary(old).OutstandingBalanceMinor);
    }

    [Fact]
    public async Task ConcurrentCheckoutSameKey_CreatesOneAttemptAcrossThreeRounds()
    {
        using var t = new FileTestDb();
        await using var setup = t.NewContext();
        await ConfigureDeposit(setup);
        foreach (var start in new[] { 9 * 60, 10 * 60, 11 * 60 })
        {
            var id = await BookPending(setup, CairoTime.Today.AddDays(8), start);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                await using var db = t.NewContext();
                try
                {
                    var result = await new PaymentService(db, Gateway(), TimeProvider.System)
                        .CreateCheckoutAsync(id, PatientUserId, $"same-key-{start}");
                    return (Status: 200, Error: "", AttemptId: result.Id);
                }
                catch (ApiException ex) { return (Status: ex.Status, Error: ex.Message, AttemptId: 0L); }
                catch (Exception ex) { return (Status: 500, Error: ex.GetType().Name, AttemptId: 0L); }
            })).ToArray();
            gate.SetResult();
            var outcomes = await Task.WhenAll(tasks);
            Assert.DoesNotContain(outcomes, x => x.Status >= 500);
            Assert.Single(outcomes.Select(x => x.AttemptId).Where(x => x != 0).Distinct());
            await using var check = t.NewContext();
            Assert.Equal(1, await check.PaymentAttempts.CountAsync(x => x.AppointmentID == id));
            Assert.Equal(0, await check.Payments.CountAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ConcurrentSuccessfulEvent_IsOneLedgerOneAuditAndOneEvent(int round)
    {
        using var t = new FileTestDb();
        await using var setup = t.NewContext();
        await ConfigureDeposit(setup);
        var id = await BookPending(setup, CairoTime.Today.AddDays(9), 10 * 60);
        var attempt = await new PaymentService(setup, Gateway(), TimeProvider.System)
            .CreateCheckoutAsync(id, PatientUserId, "parallel-event");
        var incoming = new VerifiedPaymentEvent("Simulated", $"EVENT-PARALLEL-{round}", $"TX-PARALLEL-{round}",
            attempt.MerchantReference, attempt.ProviderOrderReference!, "Succeeded", attempt.AmountMinor, attempt.Currency);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = t.NewContext();
            try
            {
                await new PaymentReconciliationService(db, TimeProvider.System)
                    .ApplyAsync(incoming, new AuditService(db, null));
                return 200;
            }
            catch (ApiException ex) { return ex.Status; }
            catch { return 500; }
        })).ToArray();
        gate.SetResult();
        var statuses = await Task.WhenAll(tasks);
        Assert.DoesNotContain(statuses, x => x >= 500);
        await using var check = t.NewContext();
        Assert.Equal(1, await check.Payments.CountAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid));
        Assert.Equal(1, await check.PaymentProviderEvents.CountAsync(x => x.ProviderEventReference == incoming.EventReference));
        Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.Action == AuditActions.PaymentOnlineSucceeded));
        Assert.Equal(Lookup.Confirmed, await check.Appointments.Where(x => x.AppointmentID == id)
            .Select(x => x.BookingStatusID).SingleAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ConcurrentClinicBalanceCollection_NeverOvercollects(int round)
    {
        using var t = new FileTestDb();
        await using var setup = t.NewContext();
        await ConfigureDeposit(setup);
        var id = await BookPending(setup, CairoTime.Today.AddDays(10), 10 * 60);
        var attempt = await new PaymentService(setup, Gateway(), TimeProvider.System)
            .CreateCheckoutAsync(id, PatientUserId, $"balance-race-deposit-{round}");
        await new PaymentService(setup, Gateway(), TimeProvider.System).SimulateAsync(attempt, new AuditService(setup, null));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            await using var db = t.NewContext();
            try
            {
                var result = await Appointments(db, ReceptionUserId, "Receptionist").PayCash(id);
                return (await Result(result)).Status;
            }
            catch { return 500; }
        })).ToArray();
        gate.SetResult();
        var statuses = await Task.WhenAll(tasks);
        Assert.DoesNotContain(statuses, x => x >= 500);
        await using var check = t.NewContext();
        Assert.Equal(1, await check.Payments.CountAsync(x => x.AppointmentID == id && x.Purpose == PaymentModels.ClinicBalance));
        Assert.Equal(50_000, (await check.Payments.Where(x => x.AppointmentID == id && x.PaidAt != null)
            .Select(x => x.Amount).ToListAsync()).Sum(Money.Minor));
        var appointment = await check.Appointments.Include(x => x.FinancialTerms).Include(x => x.Payments)
            .SingleAsync(x => x.AppointmentID == id);
        Assert.Equal(0, PaymentFinancials.Summary(appointment).OutstandingBalanceMinor);
    }

    [Fact]
    public async Task HoldExpiryThenLateSuccess_PreservesEvidenceWithoutConfirmingOrDisplacingRebooking()
    {
        using var t = new TestDb();
        var db = t.Db;
        await ConfigureDeposit(db);
        var date = CairoTime.Today.AddDays(11);
        var id = await BookPending(db, date, 10 * 60);
        var attempt = await new PaymentService(db, Gateway(), TimeProvider.System)
            .CreateCheckoutAsync(id, PatientUserId, "late-payment");
        var appointment = await db.Appointments.SingleAsync(x => x.AppointmentID == id);
        appointment.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        appointment.HoldExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        
        await db.SaveChangesAsync();
        Assert.Equal(1, await SchedulingService.ExpireHoldsAsync(db));
        var rebook = await Result(await Appointments(db, PatientUserId, "Patient").Book(new BookDto
        {
            SessionID = await SessionId(db, date), StartMinutes = 10 * 60,
            PatientID = PatientSonId, PaymentMethod = "Cash"
        }));
        Assert.Equal(200, rebook.Status);
        var incoming = new VerifiedPaymentEvent("Simulated", "LATE-EVENT-1", "LATE-TX-1",
            attempt.MerchantReference, attempt.ProviderOrderReference!, "Succeeded", attempt.AmountMinor, attempt.Currency);
        var eventRow = await new PaymentReconciliationService(db, TimeProvider.System)
            .ApplyAsync(incoming, new AuditService(db, null));
        Assert.Equal("RequiresReconciliation", eventRow.ProcessingStatus);
        Assert.Equal("PendingReview", await db.PaymentAttempts.Where(x => x.Id == attempt.Id)
            .Select(x => x.ReconciliationStatus).SingleAsync());
        Assert.Equal(0, await db.Payments.CountAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid));
        Assert.Equal(Lookup.Cancelled, await db.Appointments.Where(x => x.AppointmentID == id)
            .Select(x => x.BookingStatusID).SingleAsync());
        Assert.Equal(Lookup.Confirmed, await db.Appointments.Where(x => x.AppointmentID == rebook.Body!.Value.GetProperty("id").GetInt32())
            .Select(x => x.BookingStatusID).SingleAsync());
    }

    [Fact]
    public async Task LateFailedEventAfterSuccess_IsIgnoredWithoutDowngradingLedger()
    {
        using var t = new TestDb();
        var db = t.Db;
        var id = await BookCash(db, CairoTime.Today.AddDays(12), 10 * 60);
        var paymentService = new PaymentService(db, Gateway(), TimeProvider.System);
        var attempt = await paymentService.CreateCheckoutAsync(id, PatientUserId, "success-then-failure");
        await paymentService.SimulateAsync(attempt, new AuditService(db, null));
        var attemptRow = await db.PaymentAttempts.SingleAsync(x => x.Id == attempt.Id);
        var late = new VerifiedPaymentEvent("Simulated", "LATE-FAILURE-1", attemptRow.ProviderTransactionReference!,
            attemptRow.MerchantReference, attemptRow.ProviderOrderReference!, "Failed", attemptRow.AmountMinor, attemptRow.Currency);
        var eventRow = await new PaymentReconciliationService(db, TimeProvider.System)
            .ApplyAsync(late, new AuditService(db, null));
        Assert.Equal("Ignored", eventRow.ProcessingStatus);
        Assert.Equal("Succeeded", await db.PaymentAttempts.Where(x => x.Id == attempt.Id).Select(x => x.Status).SingleAsync());
        Assert.Equal(1, await db.Payments.CountAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid));
    }

    [Fact]
    public async Task RefundReservations_UnknownOutcomeRetainsCapacityUntilRecovery()
    {
        using var t = new TestDb();
        var db = t.Db;
        var id = await BookCash(db, CairoTime.Today.AddDays(13), 10 * 60);
        // Online full payment on a legacy cash booking exercises the gateway refund boundary.
        var checkout = await new PaymentService(db, Gateway(), TimeProvider.System)
            .CreateCheckoutAsync(id, PatientUserId, "unknown-source");
        await new PaymentService(db, Gateway(), TimeProvider.System).SimulateAsync(checkout, new AuditService(db, null));
        var payment = await db.Payments.SingleAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid);
        var gateway = new RecoverableRefundGateway();
        var service = new PaymentRefundService(db, Gateway(gateway), TimeProvider.System);
        await Assert.ThrowsAsync<ApiException>(() => service.RefundAsync(payment.PaymentID, 100m, "unknown-refund",
            "test", AdminUserId, new AuditService(db, null)));
        var unknown = await db.PaymentRefundRequests.SingleAsync(x => x.IdempotencyKey == "unknown-refund");
        Assert.Equal("Unknown", unknown.Status);
        Assert.Equal(0, await db.PaymentRefunds.CountAsync(x => x.PaymentID == payment.PaymentID));
        await Assert.ThrowsAsync<ApiException>(() => service.RefundAsync(payment.PaymentID, 401m, "other-refund",
            "test", AdminUserId, new AuditService(db, null)));
        gateway.ThrowOnRequest = false;
        var recovered = await service.RefundAsync(payment.PaymentID, 100m, "unknown-refund",
            "test", AdminUserId, new AuditService(db, null));
        Assert.False(recovered.Replayed);
        Assert.Equal(1, await db.PaymentRefunds.CountAsync(x => x.PaymentID == payment.PaymentID));
        Assert.Equal("Refunded", await db.PaymentRefundRequests.Where(x => x.IdempotencyKey == "unknown-refund")
            .Select(x => x.Status).SingleAsync());
    }

    [Fact]
    public async Task RefundFailureReleasesReservation_AndDuplicateConfirmationIsIdempotent()
    {
        using var t = new TestDb();
        var db = t.Db;
        var id = await BookCash(db, CairoTime.Today.AddDays(14), 10 * 60);
        var checkout = await new PaymentService(db, Gateway(), TimeProvider.System)
            .CreateCheckoutAsync(id, PatientUserId, "failure-source");
        await new PaymentService(db, Gateway(), TimeProvider.System).SimulateAsync(checkout, new AuditService(db, null));
        var payment = await db.Payments.SingleAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid);
        var gateway = new RecoverableRefundGateway { ThrowOnRequest = false, ReturnFailure = true };
        var failed = await Assert.ThrowsAsync<ApiException>(() => new PaymentRefundService(db, Gateway(gateway), TimeProvider.System)
            .RefundAsync(payment.PaymentID, 100m, "failed-refund", "test", AdminUserId, new AuditService(db, null)));
        Assert.Equal(502, failed.Status);
        Assert.Equal("Failed", await db.PaymentRefundRequests.Where(x => x.IdempotencyKey == "failed-refund")
            .Select(x => x.Status).SingleAsync());
        Assert.Equal(0, await db.PaymentRefunds.CountAsync(x => x.PaymentID == payment.PaymentID));

        gateway.ReturnFailure = false;
        var service = new PaymentRefundService(db, Gateway(gateway), TimeProvider.System);
        var first = await service.RefundAsync(payment.PaymentID, 100m, "replay-refund", "test", AdminUserId, new AuditService(db, null));
        var second = await service.RefundAsync(payment.PaymentID, 100m, "replay-refund", "test", AdminUserId, new AuditService(db, null));
        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(1, await db.PaymentRefunds.CountAsync(x => x.PaymentID == payment.PaymentID));
        var refreshed = await db.Payments.SingleAsync(x => x.PaymentID == payment.PaymentID);
        Assert.Equal(100m, refreshed.RefundedAmount);
    }

    [Fact]
    public async Task ReportsExposeLedgerTotalsReservationsAndReconciliationExceptions()
    {
        using var t = new TestDb();
        var db = t.Db;
        await ConfigureDeposit(db);
        var cashId = await BookCash(db, CairoTime.Today.AddDays(15), 10 * 60);
        await Result(await Appointments(db, ReceptionUserId, "Receptionist").PayCash(cashId));
        var onlineId = await BookPending(db, CairoTime.Today.AddDays(15), 11 * 60);
        var onlineAttempt = await new PaymentService(db, Gateway(), TimeProvider.System)
            .CreateCheckoutAsync(onlineId, PatientUserId, "report-deposit");
        await new PaymentService(db, Gateway(), TimeProvider.System).SimulateAsync(onlineAttempt, new AuditService(db, null));
        await Result(await Appointments(db, ReceptionUserId, "Receptionist").PayCash(onlineId));
        var deposit = await db.Payments.SingleAsync(x => x.AppointmentID == onlineId && x.Purpose == PaymentModels.BookingDeposit);
        await AdminPayments(db).Refund(deposit.PaymentID, new RefundDto { Amount = 20m, IdempotencyKey = "report-refund" });
        var cash = await db.Payments.SingleAsync(x => x.AppointmentID == cashId && x.Purpose == PaymentModels.FullPayment);
        db.PaymentRefundRequests.Add(new PaymentRefundRequest
        {
            PaymentID = cash.PaymentID, IdempotencyKey = "report-pending-refund", AmountMinor = 1_000,
            Currency = "EGP", Provider = "Simulated", Status = "RefundPending"
        });
        db.PaymentAttempts.Add(new PaymentAttempt
        {
            AppointmentID = cashId, Purpose = PaymentModels.ClinicBalance, Provider = "Simulated",
            MerchantReference = "REPORT-RECON-ATTEMPT", IdempotencyKey = "report-recon-key", AmountMinor = 1_000,
            Currency = "EGP", Status = "RequiresReconciliation", ReconciliationStatus = "PendingReview",
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(15)
        });
        await db.SaveChangesAsync();
        var report = await Result(await Admin(db).Reports());
        Assert.Equal(1_000m, report.Body!.Value.GetProperty("grossCapturedFunds").GetDecimal());
        Assert.Equal(20m, report.Body.Value.GetProperty("confirmedRefundedFunds").GetDecimal());
        Assert.Equal(980m, report.Body.Value.GetProperty("netCapturedFunds").GetDecimal());
        Assert.Equal(50m, report.Body.Value.GetProperty("onlineDeposits").GetDecimal());
        Assert.Equal(950m, report.Body.Value.GetProperty("cashCollected").GetDecimal());
        Assert.Equal(10m, report.Body.Value.GetProperty("pendingRefundReservations").GetDecimal());
        Assert.True(report.Body.Value.GetProperty("reconciliationExceptions").GetInt32() >= 1);
        Assert.Equal(2, report.Body.Value.GetProperty("paidCount").GetInt32());
    }

    [Fact]
    public void FinancialRoutesDeclareRoleBoundaries()
    {
        var policy = typeof(ClinicPaymentPoliciesController).GetCustomAttribute<AuthorizeAttribute>();
        var payments = typeof(AdminPaymentsController).GetCustomAttribute<AuthorizeAttribute>();
        var patientCheckout = typeof(PatientPaymentsController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.Equal("PlatformAdmin", policy?.Roles);
        Assert.Equal("PlatformAdmin", payments?.Roles);
        Assert.Equal("Patient", patientCheckout?.Roles);
    }

    private sealed class RecoverableRefundGateway : IPaymentGateway
    {
        public bool ThrowOnRequest { get; set; } = true;
        public bool ReturnFailure { get; set; }
        public string Provider => "Simulated";
        public Task<GatewayCheckoutResult> CreateCheckoutAsync(GatewayCheckoutRequest request, CancellationToken ct) =>
            Task.FromResult(new GatewayCheckoutResult("Pending", "SIM-ORDER"));
        public Task<GatewayCheckoutResult> RetrievePaymentAsync(string merchantReference, CancellationToken ct) =>
            Task.FromResult(new GatewayCheckoutResult("Pending", "SIM-ORDER"));
        public Task<GatewayRefundResult> RequestRefundAsync(GatewayRefundRequest request, CancellationToken ct)
        {
            if (ThrowOnRequest) throw new InvalidOperationException("indeterminate");
            return Task.FromResult(ReturnFailure
                ? new GatewayRefundResult("Failed", null, "provider_rejected")
                : new GatewayRefundResult("Refunded", "SIM-REFUND-RECOVERED"));
        }
        public Task<GatewayRefundResult> RetrieveRefundAsync(string merchantReference, CancellationToken ct) =>
            Task.FromResult(new GatewayRefundResult("Refunded", "SIM-REFUND-RECOVERED"));
        public Task<VerifiedPaymentEvent> ConfirmSimulationAsync(GatewayCheckoutRequest request, string orderReference, CancellationToken ct) =>
            Task.FromResult(new VerifiedPaymentEvent(Provider, "EVENT", "TX", request.MerchantReference,
                orderReference, "Succeeded", request.AmountMinor, request.Currency));
    }
}
