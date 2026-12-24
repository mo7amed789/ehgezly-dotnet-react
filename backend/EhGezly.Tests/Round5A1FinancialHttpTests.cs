using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public sealed partial class Round5A1PaymentReliabilityTests
{
    [Fact]
    public async Task ActualHttp_PolicyPermissionsAndFinancialScope()
    {
        using var file = new FileTestDb();
        await using var host = await NotificationTestHost.StartAsync(file, jobs: false);
        const string policy = "/api/admin/clinics/1/payment-policy";
        var input = new PaymentPolicyInput(PaymentModels.Deposit, "FixedAmount", 5_000, "EGP", true, true);
        using (var denied = await host.Client.PostAsJsonAsync(policy, input))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        foreach (var email in new[] { "patient@ehgezly.local", "doctor@ehgezly.local", "reception@ehgezly.local" })
        {
            host.Authorize(await host.LoginAsync(email));
            using var denied = await host.Client.PostAsJsonAsync(policy, input);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var reporting = await host.Client.GetAsync("/api/admin/reports");
            Assert.Equal(HttpStatusCode.Forbidden, reporting.StatusCode);
        }
        host.Authorize(await host.LoginAsync("admin@ehgezly.local"));
        using (var created = await host.Client.PostAsJsonAsync(policy, input)) Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        foreach (var invalid in new[]
        {
            input with { CollectionModel = PaymentModels.Direct }, input with { CollectionModel = PaymentModels.Full },
            input with { DepositCalculationType = "Percentage", DepositPercentageBasisPoints = 1000 },
            input with { Currency = "USD" }, input with { FixedDepositMinor = 50_000_000 }
        })
        {
            using var rejected = await host.Client.PostAsJsonAsync(policy, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        int id = 0;
        await host.DbAsync(async db =>
        {
            id = await BookPending(db, CairoTime.Today.AddDays(4), 600);
            Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.Action == "payment.policy_created"));
            Assert.Equal(1, await db.ClinicPaymentPolicies.CountAsync(x => x.IsActive));
        });
        host.Authorize(await host.LoginAsync("patient@ehgezly.local"));
        using (var denied = await host.Client.PostAsJsonAsync($"/api/appointments/{id}/pay", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var checkout = await host.Client.PostAsJsonAsync("/api/payments/checkout", new { appointmentId = id, idempotencyKey = "http-checkout" }))
            Assert.Equal(HttpStatusCode.OK, checkout.StatusCode);
        using (var paid = await host.Client.PostAsJsonAsync($"/api/appointments/{id}/pay-online", new { idempotencyKey = "http-checkout" }))
        {
            Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
            var body = await paid.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Confirmed", body.GetProperty("status").GetString());
            Assert.False(body.GetProperty("paid").GetBoolean());
        }
        // A new unrelated patient cannot read or collect another patient's payment attempt.
        using var register = await host.Client.PostAsJsonAsync("/api/auth/register", new
        {
            fullName = "Financial scope outsider", email = "financial-outsider@example.test", phone = "01099887722", password = "Synthetic!12345"
        });
        Assert.Equal(HttpStatusCode.OK, register.StatusCode);
        var account = await register.Content.ReadFromJsonAsync<JsonElement>();
        host.Authorize(account.GetProperty("token").GetString()!);
        var appointments = await host.Client.GetFromJsonAsync<JsonElement>("/api/appointments");
        Assert.Empty(appointments.EnumerateArray());
        using (var checkout = await host.Client.PostAsJsonAsync("/api/payments/checkout", new { appointmentId = id, idempotencyKey = "outsider" }))
            Assert.Equal(HttpStatusCode.NotFound, checkout.StatusCode);
        host.Authorize(await host.LoginAsync("doctor@ehgezly.local"));
        var doctorAppointments = await host.Client.GetFromJsonAsync<JsonElement>("/api/appointments");
        Assert.Single(doctorAppointments.EnumerateArray());
        Assert.True(doctorAppointments[0].TryGetProperty("financial", out _));
        Assert.False(doctorAppointments[0].TryGetProperty("providerTransactionReference", out _));
    }

    [Fact]
    public async Task ReconciliationSurvivesActualHostRestartAndNoAutomaticFinalization()
    {
        using var file = new FileTestDb();
        long eventId = 0;
        await using (var host = await NotificationTestHost.StartAsync(file, jobs: false))
        {
            await host.DbAsync(async db =>
            {
                await ConfigureDeposit(db);
                var id = await BookPending(db, CairoTime.Today.AddDays(4), 600);
                var attempt = await new PaymentService(db, Gateway(), TimeProvider.System).CreateCheckoutAsync(id, PatientUserId, "restart-evidence");
                await db.Appointments.Where(x => x.AppointmentID == id).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.CreatedAt, DateTime.UtcNow.AddMinutes(-30))
                    .SetProperty(x => x.HoldExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
                var row = await new PaymentReconciliationService(db, TimeProvider.System).ApplyAsync(Success(attempt), new AuditService(db, null));
                Assert.Equal("RequiresReconciliation", row.ProcessingStatus);
                eventId = row.Id;
            });
        }
        await using var restarted = await NotificationTestHost.StartAsync(file, jobs: false);
        await restarted.DbAsync(async db =>
        {
            Assert.Equal("RequiresReconciliation", (await db.PaymentProviderEvents.SingleAsync(x => x.Id == eventId)).ProcessingStatus);
            Assert.Equal("PendingReview", (await db.PaymentAttempts.SingleAsync()).ReconciliationStatus);
            Assert.Equal(0, await db.Payments.CountAsync(x => x.PaidAt != null));
            Assert.Empty(await db.PaymentRefunds.ToListAsync());
        });
    }

    [Fact]
    public async Task MigrationMatrix_EmptyRound41AndRerunPreserveHistoricalRows()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        var expected = new[] { "20261219110358_Round3Baseline", "20261219112536_Round3AuditLogs", "20261219143408_Round4Notifications", "20261219205607_Round5APaymentArchitecture", "20261221200522_Round6AClinicQueues", "20261222111050_Round6EDisplayAuth", "20261222155125_Round7ADoctorWorkspace", "20261223035544_Round7BCaseManagement", "20261223092546_Round8FixAllHardening", "20261223194822_NoShowProtectionAndFlowCompletion", "20261223201321_DoctorSelfSignupApproval", "20261224050649_DoctorOwnClinic", "20261224053140_DoctorInvitesAndSessionSource", "20261224070000_SecurityReviewSessionClose", "20261224080000_RemoveEmailManualPasswordReset", "20261224090000_MergeFkOwnershipEventKey", "20261224175108_ClinicMapCoordinates", "20261224175832_ClinicPhotos" };
        Assert.Equal(expected, await db.Database.GetAppliedMigrationsAsync());
        var id = await BookCash(db, CairoTime.Today.AddDays(4), 600);
        await Appointments(db, ReceptionUserId, "Receptionist").PayCash(id);
        var paymentId = (await db.Payments.SingleAsync()).PaymentID;
        await AdminPayments(db).Refund(paymentId, new RefundDto { Amount = 20, IdempotencyKey = "migration-refund" });
        var audit = await db.AuditLogs.Select(x => x.Id).ToListAsync();
        var notifications = await db.Notifications.Select(x => x.NotificationID).ToListAsync();
        var refundId = (await db.PaymentRefunds.SingleAsync()).RefundID;
        // Disposable downgrade only constructs the preceding schema; never applied to Development.
        await db.GetService<IMigrator>().MigrateAsync(expected[2]);
        db.ChangeTracker.Clear();
        await db.Database.MigrateAsync();
        await db.Database.MigrateAsync();
        // App startup re-installs custom triggers EF table rebuilds drop (Round 8).
        await DatabaseMigrator.EnsureTriggersAsync(db);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(expected, await db.Database.GetAppliedMigrationsAsync());
        Assert.Equal(paymentId, (await db.Payments.SingleAsync()).PaymentID);
        Assert.Equal(refundId, (await db.PaymentRefunds.SingleAsync()).RefundID);
        Assert.Equal(450m, (await db.Payments.SingleAsync()).Amount);
        Assert.Equal(20m, (await db.Payments.SingleAsync()).RefundedAmount);
        Assert.Equal(audit, await db.AuditLogs.Select(x => x.Id).ToListAsync());
        Assert.Equal(notifications, await db.Notifications.Select(x => x.NotificationID).ToListAsync());
        var triggers = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='trigger' AND name LIKE 'trg_Appointments_%NoOverlap_%'").ToListAsync();
        Assert.Equal(4, triggers.Count); // doctor + patient overlap, insert + update
    }

    [Fact]
    public async Task RefundsAcrossChannels_CancelledAndCompletedRefundsDoNotBecomeCollectibleDebt()
    {
        using var file = new FileTestDb();
        await using var db = file.NewContext();
        await ConfigureDeposit(db);
        var id = await BookPending(db, CairoTime.Today.AddDays(4), 600);
        var service = new PaymentService(db, Gateway(), TimeProvider.System);
        await service.SimulateAsync(await service.CreateCheckoutAsync(id, PatientUserId, "refund-channels"), new AuditService(db, null));
        await Appointments(db, ReceptionUserId, "Receptionist").PayCash(id);
        var deposit = await db.Payments.SingleAsync(x => x.Purpose == PaymentModels.BookingDeposit);
        var cash = await db.Payments.SingleAsync(x => x.Purpose == PaymentModels.ClinicBalance);
        Assert.Equal(200, (await Result(await AdminPayments(db).Refund(deposit.PaymentID, new RefundDto { Amount = 20, IdempotencyKey = "deposit-part" }))).Status);
        db.ChangeTracker.Clear();
        Assert.Equal(20, (await db.Payments.SingleAsync(x => x.PaymentID == deposit.PaymentID)).RefundedAmount);
        Assert.Equal(200, (await Result(await AdminPayments(db).Refund(deposit.PaymentID, new RefundDto { Amount = 30, IdempotencyKey = "deposit-rest" }))).Status);
        db.ChangeTracker.Clear();
        var a = await db.WithDetails().SingleAsync();
        var summary = PaymentFinancials.Summary(a);
        Assert.Equal(50_000, summary.GrossCapturedMinor);
        Assert.Equal(5_000, summary.ConfirmedRefundedMinor);
        Assert.Equal(45_000, summary.NetCapturedMinor);
        Assert.Equal(450, (await db.Payments.SingleAsync(x => x.PaymentID == cash.PaymentID)).Amount);
        Assert.Equal(0, (await db.Payments.SingleAsync(x => x.PaymentID == cash.PaymentID)).RefundedAmount);
        Assert.Equal(400, (await Result(await Appointments(db, PatientUserId, "Patient").ChangeStatus(id, new StatusDto { Status = "Cancelled" }))).Status);
        // A completed-service refund does not reopen collectible clinic debt.
        a.BookingStatusID = Lookup.Completed;
        await db.SaveChangesAsync();
        Assert.Equal(0, PaymentFinancials.Summary(a).OutstandingBalanceMinor);
        a.BookingStatusID = Lookup.Confirmed;
        await db.SaveChangesAsync();
        await AdminPayments(db).Refund(cash.PaymentID, new RefundDto { Amount = 450, IdempotencyKey = "cash-refund" });
        Assert.Equal(200, (await Result(await Appointments(db, PatientUserId, "Patient").ChangeStatus(id, new StatusDto { Status = "Cancelled" }))).Status);
        db.ChangeTracker.Clear();
        Assert.Equal(0, PaymentFinancials.Summary(await db.WithDetails().SingleAsync()).OutstandingBalanceMinor);
        Assert.Equal(0, await db.Appointments.CountAsync(x => Lookup.Occupying.Contains(x.BookingStatusID)));
        Assert.Equal(0, (await Result(await Admin(db).Reports())).Body!.Value.GetProperty("outstandingClinicBalances").GetDecimal());
    }
}
