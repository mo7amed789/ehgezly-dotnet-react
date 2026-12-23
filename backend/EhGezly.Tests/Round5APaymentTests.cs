using EhGezly.Api.Data;
using Dtos = EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public sealed class Round5APaymentTests
{
    private static async Task<int> SessionId(AppDbContext db, DateOnly date) => await db.DoctorSessions
        .Where(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1 && x.SessionDate == date && x.IsActive)
        .Select(x => x.SessionID).FirstAsync();

    private static async Task ConfigureDeposit(AppDbContext db, long amount = 5_000)
    {
        db.ClinicPaymentPolicies.Add(new ClinicPaymentPolicy
        {
            ClinicID = Clinic1, CollectionModel = PaymentModels.Deposit, DepositCalculationType = "FixedAmount",
            FixedDepositMinor = amount, Currency = "EGP", CashBookingEnabled = true, OnlineBookingEnabled = true, Version = 1
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task BookingDeposit_SnapshotsTerms_PaysDepositThenOnlyRemainingCashBalance()
    {
        using var t = new TestDb();
        var db = t.Db;
        var assignment = await db.DoctorClinics.SingleAsync(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1);
        assignment.ConsultationPrice = 500m;
        await ConfigureDeposit(db);
        var date = CairoTime.Today.AddDays(1);
        var (bookStatus, bookBody) = await Result(await Appointments(db, PatientUserId, "Patient").Book(new Dtos.BookDto
        {
            SessionID = await SessionId(db, date), StartMinutes = 10 * 60, PatientID = PatientSelfId, PaymentMethod = "Online"
        }));
        Assert.Equal(200, bookStatus);
        var id = bookBody!.Value.GetProperty("id").GetInt32();
        Assert.Equal(50m, bookBody.Value.GetProperty("paymentAmount").GetDecimal());
        Assert.Equal(50_000, bookBody.Value.GetProperty("financial").GetProperty("consultationAmountMinor").GetInt64());
        Assert.Equal(5_000, bookBody.Value.GetProperty("financial").GetProperty("requiredOnlineAmountMinor").GetInt64());

        var patient = Appointments(db, PatientUserId, "Patient");
        var (paidStatus, paidBody) = await Result(await patient.PayOnline(id, new Dtos.PayOnlineDto { IdempotencyKey = "deposit-1" }));
        Assert.Equal(200, paidStatus);
        Assert.Equal("Confirmed", paidBody!.Value.GetProperty("status").GetString());
        Assert.False(paidBody.Value.GetProperty("paid").GetBoolean());
        Assert.True(paidBody.Value.GetProperty("hasCapturedFunds").GetBoolean());
        Assert.Equal("PartiallyPaid", paidBody.Value.GetProperty("financial").GetProperty("financialStatus").GetString());
        Assert.Equal(45_000, paidBody.Value.GetProperty("financial").GetProperty("outstandingBalanceMinor").GetInt64());

        var (replayStatus, _) = await Result(await patient.PayOnline(id, new Dtos.PayOnlineDto { IdempotencyKey = "deposit-1" }));
        Assert.Equal(200, replayStatus);
        Assert.Equal(1, await db.Payments.CountAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid));
        Assert.Equal(1, await db.PaymentProviderEvents.CountAsync());

        var receptionist = Appointments(db, ReceptionUserId, "Receptionist");
        var (cashStatus, cashBody) = await Result(await receptionist.PayCash(id));
        Assert.Equal(200, cashStatus);
        Assert.True(cashBody!.Value.GetProperty("paid").GetBoolean());
        Assert.Equal("Paid", cashBody.Value.GetProperty("financial").GetProperty("financialStatus").GetString());
        Assert.Equal(0, cashBody.Value.GetProperty("financial").GetProperty("outstandingBalanceMinor").GetInt64());
        var payments = await db.Payments.Where(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid).ToListAsync();
        Assert.Equal(2, payments.Count);
        Assert.Contains(payments, x => x.Purpose == PaymentModels.BookingDeposit && x.Amount == 50m);
        Assert.Contains(payments, x => x.Purpose == PaymentModels.ClinicBalance && x.Amount == 450m);
        // Round 8 (B-33): paying an already-settled appointment is an idempotent replay.
        Assert.Equal(200, (await Result(await receptionist.PayCash(id))).Status);
    }

    [Fact]
    public async Task PolicyAndPriceChanges_AreProspective_AndInvalidPolicyIsRejected()
    {
        using var t = new TestDb();
        var db = t.Db;
        await ConfigureDeposit(db);
        var date = CairoTime.Today.AddDays(2);
        var first = await Result(await Appointments(db, PatientUserId, "Patient").Book(new Dtos.BookDto
        {
            SessionID = await SessionId(db, date), StartMinutes = 10 * 60, PatientID = PatientSelfId, PaymentMethod = "Online"
        }));
        var firstId = first.Body!.Value.GetProperty("id").GetInt32();
        var oldTerms = await db.AppointmentFinancialTerms.SingleAsync(x => x.AppointmentID == firstId);

        var assignment = await db.DoctorClinics.SingleAsync(x => x.DoctorID == Doctor1 && x.ClinicID == Clinic1);
        assignment.ConsultationPrice = 600m;
        var service = new ClinicPaymentPolicyService(db);
        await service.CreateAsync(Clinic1, new PaymentPolicyInput(PaymentModels.Deposit, "FixedAmount", 6_000, "EGP", true, true), new AuditService(db, null));
        var second = await Result(await Appointments(db, PatientUserId, "Patient").Book(new Dtos.BookDto
        {
            SessionID = await SessionId(db, date), StartMinutes = 11 * 60, PatientID = PatientSonId, PaymentMethod = "Online"
        }));
        var secondId = second.Body!.Value.GetProperty("id").GetInt32();
        var newTerms = await db.AppointmentFinancialTerms.SingleAsync(x => x.AppointmentID == secondId);
        Assert.Equal(45_000, oldTerms.ConsultationAmountMinor);
        Assert.Equal(5_000, oldTerms.RequiredOnlineAmountMinor);
        Assert.Equal(60_000, newTerms.ConsultationAmountMinor);
        Assert.Equal(6_000, newTerms.RequiredOnlineAmountMinor);
        Assert.True(newTerms.PaymentPolicyVersion > oldTerms.PaymentPolicyVersion);

        await Assert.ThrowsAsync<ApiException>(() => service.CreateAsync(Clinic1,
            new PaymentPolicyInput(PaymentModels.Deposit, "Percentage", 5_000, "EGP", true, true, 1500), new AuditService(db, null)));
    }

    [Fact]
    public async Task Reconciliation_RejectsMismatch_PreservesEvidence_AndReplayIsIdempotent()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(3);
        var (bookStatus, body) = await Result(await Appointments(db, PatientUserId, "Patient").Book(new Dtos.BookDto
        {
            SessionID = await SessionId(db, date), StartMinutes = 10 * 60, PatientID = PatientSelfId, PaymentMethod = "Online"
        }));
        Assert.Equal(200, bookStatus);
        var id = body!.Value.GetProperty("id").GetInt32();
        var controller = Appointments(db, PatientUserId, "Patient");
        Assert.Equal(200, (await Result(await controller.PayOnline(id, new Dtos.PayOnlineDto { IdempotencyKey = "event-key-1" }))).Status);
        var eventRow = await db.PaymentProviderEvents.SingleAsync();
        var payments = await db.Payments.CountAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid);
        var notificationCount = await db.Notifications.CountAsync(x => x.RelatedAppointmentID == id);
        var replay = new VerifiedPaymentEvent("Simulated", eventRow.ProviderEventReference, eventRow.ProviderTransactionReference,
            eventRow.MerchantReference, eventRow.ProviderOrderReference, eventRow.EventType, eventRow.AmountMinor, eventRow.Currency);
        var applied = await new PaymentReconciliationService(db, TimeProvider.System).ApplyAsync(replay, new AuditService(db, null));
        Assert.Equal(eventRow.Id, applied.Id);
        Assert.Equal(payments, await db.Payments.CountAsync(x => x.AppointmentID == id && x.PaymentStatusID == Lookup.PayPaid));
        Assert.Equal(notificationCount, await db.Notifications.CountAsync(x => x.RelatedAppointmentID == id));

        var mismatch = new VerifiedPaymentEvent("Simulated", "SIM-EVENT-MISMATCH", "SIM-TXN-MISMATCH",
            eventRow.MerchantReference, eventRow.ProviderOrderReference, "Succeeded", eventRow.AmountMinor + 1, eventRow.Currency);
        var rejected = await new PaymentReconciliationService(db, TimeProvider.System)
            .ApplyAsync(mismatch, new AuditService(db, null));
        // Round 8 (B-15): captured-but-unmatched funds need reconciliation, not silent rejection.
        Assert.Equal("RequiresReconciliation", rejected.ProcessingStatus);
        Assert.Equal("amount_mismatch", rejected.FailureCode);
    }

    [Fact]
    public async Task FullyRefundedDeposit_CanCancelWithoutOutstandingDebt()
    {
        using var t = new TestDb();
        var db = t.Db;
        await ConfigureDeposit(db);
        var date = CairoTime.Today.AddDays(4);
        var (_, body) = await Result(await Appointments(db, PatientUserId, "Patient").Book(new Dtos.BookDto
        {
            SessionID = await SessionId(db, date), StartMinutes = 10 * 60, PatientID = PatientSelfId, PaymentMethod = "Online"
        }));
        var id = body!.Value.GetProperty("id").GetInt32();
        var patient = Appointments(db, PatientUserId, "Patient");
        await patient.PayOnline(id, new Dtos.PayOnlineDto { IdempotencyKey = "refund-deposit" });
        var deposit = await db.Payments.SingleAsync(x => x.AppointmentID == id && x.Purpose == PaymentModels.BookingDeposit);
        var refund = await AdminPayments(db).Refund(deposit.PaymentID, new Dtos.RefundDto { Amount = deposit.Amount, IdempotencyKey = "refund-1" });
        Assert.Equal(200, (await Result(refund)).Status);
        var refundRequest = await db.PaymentRefundRequests.SingleAsync(x => x.PaymentID == deposit.PaymentID);
        Assert.Equal("Refunded", refundRequest.Status);
        Assert.NotNull(refundRequest.RefundID);
        var cancelled = await patient.ChangeStatus(id, new Dtos.StatusDto { Status = "Cancelled" });
        Assert.Equal(200, (await Result(cancelled)).Status);
        db.ChangeTracker.Clear();
        var appointment = await db.Appointments.Include(x => x.FinancialTerms).Include(x => x.Payments)
            .SingleAsync(x => x.AppointmentID == id);
        var summary = PaymentFinancials.Summary(appointment);
        Assert.Equal(0, summary.OutstandingBalanceMinor);
        Assert.Equal("Cancelled", Lookup.StatusName(appointment.BookingStatusID));
    }
}
