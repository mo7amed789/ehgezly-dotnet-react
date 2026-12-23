using EhGezly.Api.Data;
using EhGezly.Api.Dtos;
using EhGezly.Api.Models;
using EhGezly.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static EhGezly.Tests.TestKit;

namespace EhGezly.Tests;

public class PaymentTests
{
    private static Task<int> SessionId(AppDbContext db, int doctorId, int clinicId, DateOnly date) =>
        db.DoctorSessions.AsNoTracking()
            .Where(s => s.DoctorID == doctorId && s.ClinicID == clinicId && s.SessionDate == date && s.IsActive)
            .Select(s => s.SessionID).FirstAsync();

    private static async Task<(int Status, int Id, System.Text.Json.JsonElement Body)> BookOnline(
        AppDbContext db, DateOnly date, int startMinutes, int patientId = PatientSelfId)
    {
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        var (st, body) = await Result(await Appointments(db, PatientUserId, "Patient").Book(new BookDto
        {
            SessionID = sid, StartMinutes = startMinutes, PatientID = patientId, PaymentMethod = "Online"
        }));
        var id = st == 200 ? body!.Value.GetProperty("id").GetInt32() : 0;
        return (st, id, body!.Value);
    }

    [Fact]
    public async Task CashFlow_PayOnce_CancelBlockedWhilePaid_CashCollectIsIdempotent()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(1);
        var sid = await SessionId(db, Doctor1, Clinic1, date);

        var (b, bb) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid, StartMinutes = 10 * 60, PatientID = PatientSelfId }));
        Assert.Equal(200, b);
        var apptId = bb!.Value.GetProperty("id").GetInt32();

        var (pay, pb) = await Result(await Appointments(db, ReceptionUserId, "Receptionist").PayCash(apptId));
        Assert.Equal(200, pay);
        Assert.Equal("Paid", pb!.Value.GetProperty("paymentStatus").GetString());
        Assert.Equal("Cash", pb.Value.GetProperty("paymentMethod").GetString());
        Assert.True(pb.Value.GetProperty("paid").GetBoolean());

        var (pay2, _) = await Result(await Appointments(db, ReceptionUserId, "Receptionist").PayCash(apptId));
        Assert.Equal(200, pay2); // already-settled replay is idempotent since Round 8 (B-33)

        // Paid appointment cannot be cancelled by patient or receptionist until refunded.
        var (pc, _) = await Result(await Appointments(db, PatientUserId, "Patient")
            .ChangeStatus(apptId, new StatusDto { Status = "Cancelled" }));
        Assert.Equal(400, pc);
        var (rc, _) = await Result(await Appointments(db, ReceptionUserId, "Receptionist")
            .ChangeStatus(apptId, new StatusDto { Status = "Cancelled" }));
        Assert.Equal(400, rc);

        // Doctor (seeded doctor 1) sees the appointment in his scope.
        var (dl, dlb) = await Result(await Appointments(db, DoctorUserId, "Doctor").List());
        Assert.Equal(200, dl);
        Assert.Contains(dlb!.Value.EnumerateArray(), a => a.GetProperty("id").GetInt32() == apptId);

        // Unpaid confirmed can be cancelled by its patient and frees the slot.
        var (b2, b2b) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid, StartMinutes = 10 * 60 + 30, PatientID = PatientSonId }));
        Assert.Equal(200, b2);
        var appt2 = b2b!.Value.GetProperty("id").GetInt32();
        var (c2, c2b) = await Result(await Appointments(db, PatientUserId, "Patient")
            .ChangeStatus(appt2, new StatusDto { Status = "Cancelled" }));
        Assert.Equal(200, c2);
        Assert.Equal("Cancelled", c2b!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public async Task OnlineHold_ThenOnlinePayment_Confirms_And_IdempotencyKeyPreventsDoubleCharge()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(1);

        var (st, id, body) = await BookOnline(db, date, 11 * 60);
        Assert.Equal(200, st);
        Assert.Equal("Pending", body.GetProperty("status").GetString());
        Assert.Equal("Pending", body.GetProperty("paymentStatus").GetString());
        Assert.Equal("Online", body.GetProperty("paymentMethod").GetString());
        Assert.False(body.GetProperty("paid").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.String, body.GetProperty("holdExpiresAt").ValueKind);

        var ctrl = Appointments(db, PatientUserId, "Patient");
        var (p1, pb1) = await Result(await ctrl.PayOnline(id, new PayOnlineDto { IdempotencyKey = "pay-key-1" }));
        Assert.Equal(200, p1);
        Assert.Equal("Confirmed", pb1!.Value.GetProperty("status").GetString());
        Assert.Equal("Paid", pb1.Value.GetProperty("paymentStatus").GetString());
        Assert.True(pb1.Value.GetProperty("paid").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, pb1.Value.GetProperty("holdExpiresAt").ValueKind);
        var paymentId = pb1.Value.GetProperty("paymentId").GetInt32();

        // Replaying the same idempotency key returns the same payment, no second charge.
        var (p2, pb2) = await Result(await ctrl.PayOnline(id, new PayOnlineDto { IdempotencyKey = "pay-key-1" }));
        Assert.Equal(200, p2);
        Assert.Equal(paymentId, pb2!.Value.GetProperty("paymentId").GetInt32());
        Assert.Equal(1, await db.Payments.CountAsync(p => p.AppointmentID == id && p.PaymentStatusID == Lookup.PayPaid));

        // A new key on an already-paid appointment is rejected.
        var (p3, _) = await Result(await ctrl.PayOnline(id, new PayOnlineDto { IdempotencyKey = "pay-key-2" }));
        Assert.Equal(409, p3);

        // Reusing the key for another appointment is rejected before any state check.
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        var (b2, b2b) = await Result(await ctrl.Book(new BookDto
        {
            SessionID = sid, StartMinutes = 11 * 60 + 30, PatientID = PatientSonId
        }));
        Assert.Equal(200, b2);
        var otherId = b2b!.Value.GetProperty("id").GetInt32();
        var (p4, p4b) = await Result(await ctrl.PayOnline(otherId, new PayOnlineDto { IdempotencyKey = "pay-key-1" }));
        Assert.Equal(409, p4);
        Assert.Contains("مفتاح", p4b!.Value.GetProperty("error").GetString());

        // Paying a confirmed cash appointment online works too and confirms with Online method.
        var (p5, pb5) = await Result(await ctrl.PayOnline(otherId, new PayOnlineDto { IdempotencyKey = "pay-key-3" }));
        Assert.Equal(200, p5);
        Assert.Equal("Paid", pb5!.Value.GetProperty("paymentStatus").GetString());
        Assert.Equal("Online", pb5.Value.GetProperty("paymentMethod").GetString());
    }

    [Fact]
    public async Task ExpiredHold_IsCancelledAndFreesSlot_AndLatePaymentIsRefused()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(2);

        // Case 1: sweep job cancels an expired hold and releases the slot.
        var (_, id1, _) = await BookOnline(db, date, 12 * 60);
        var appt1 = await db.Appointments.FirstAsync(a => a.AppointmentID == id1);
        appt1.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        appt1.HoldExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        
        await db.SaveChangesAsync();

        var expired = await SchedulingService.ExpireHoldsAsync(db);
        Assert.Equal(1, expired);
        db.ChangeTracker.Clear();

        var after = await db.Appointments.Include(a => a.Payments).AsNoTracking().FirstAsync(a => a.AppointmentID == id1);
        Assert.Equal(Lookup.Cancelled, after.BookingStatusID);
        Assert.Null(after.HoldExpiresAt);
        Assert.NotEmpty(after.Payments);
        Assert.All(after.Payments, p => Assert.Equal(Lookup.PayCancelled, p.PaymentStatusID));

        // Slot is free again for another patient.
        var sid = await SessionId(db, Doctor1, Clinic1, date);
        var (rebook, _) = await Result(await Appointments(db, PatientUserId, "Patient").Book(new BookDto
        {
            SessionID = sid, StartMinutes = 12 * 60, PatientID = PatientSonId
        }));
        Assert.Equal(200, rebook);

        // Case 2: paying an expired hold directly is refused and the hold is cancelled.
        var (_, id2, _) = await BookOnline(db, date, 12 * 60 + 30);
        var appt2 = await db.Appointments.FirstAsync(a => a.AppointmentID == id2);
        appt2.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        appt2.HoldExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        
        await db.SaveChangesAsync();

        var (late, lateBody) = await Result(await Appointments(db, PatientUserId, "Patient")
            .PayOnline(id2, new PayOnlineDto { IdempotencyKey = "late-key" }));
        Assert.Equal(409, late);
        Assert.Contains("انتهت مهلة الدفع", lateBody!.Value.GetProperty("error").GetString());

        db.ChangeTracker.Clear();
        var lateRow = await db.Appointments.Include(a => a.Payments).AsNoTracking().FirstAsync(a => a.AppointmentID == id2);
        Assert.Equal(Lookup.Cancelled, lateRow.BookingStatusID);
        Assert.All(lateRow.Payments, p => Assert.NotEqual(Lookup.PayPaid, p.PaymentStatusID));
    }

    [Fact]
    public async Task CashPayment_OnPendingHold_ConvertsToConfirmed_AndCancelsPendingOnlinePayment()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(3);

        var (st, id, _) = await BookOnline(db, date, 13 * 60);
        Assert.Equal(200, st);

        var (pay, pb) = await Result(await Appointments(db, ReceptionUserId, "Receptionist").PayCash(id));
        Assert.Equal(200, pay);
        Assert.Equal("Confirmed", pb!.Value.GetProperty("status").GetString());
        Assert.Equal("Paid", pb.Value.GetProperty("paymentStatus").GetString());
        Assert.Equal("Cash", pb.Value.GetProperty("paymentMethod").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, pb.Value.GetProperty("holdExpiresAt").ValueKind);

        db.ChangeTracker.Clear();
        var payments = await db.Payments.AsNoTracking().Where(p => p.AppointmentID == id).ToListAsync();
        Assert.Single(payments, p => p.PaymentStatusID == Lookup.PayPaid);
        Assert.Single(payments, p => p.PaymentStatusID == Lookup.PayCancelled && p.PaymentMethodID == Lookup.MethodOnline);
    }

    [Fact]
    public async Task Refund_ValidatesAmount_SupportsPartialThenFull_AndIsIdempotent()
    {
        using var t = new TestDb();
        var db = t.Db;
        var date = CairoTime.Today.AddDays(4);
        var sid = await SessionId(db, Doctor1, Clinic1, date);

        var (b, bb) = await Result(await Appointments(db, PatientUserId, "Patient")
            .Book(new BookDto { SessionID = sid, StartMinutes = 9 * 60, PatientID = PatientSelfId }));
        Assert.Equal(200, b);
        var apptId = bb!.Value.GetProperty("id").GetInt32();
        var (pay, pb) = await Result(await Appointments(db, ReceptionUserId, "Receptionist").PayCash(apptId));
        Assert.Equal(200, pay);
        var paymentId = pb!.Value.GetProperty("paymentId").GetInt32();
        var price = pb.Value.GetProperty("price").GetDecimal();

        // Over-refund and zero refund are rejected.
        Assert.Equal(400, (await Result(await AdminPayments(db).Refund(paymentId, new RefundDto { Amount = price + 1, IdempotencyKey = "refund-too-much" }))).Status);
        Assert.Equal(400, (await Result(await AdminPayments(db).Refund(paymentId, new RefundDto { Amount = 0, IdempotencyKey = "refund-zero-amt" }))).Status);

        // Partial refund
        var (r1, r1b) = await Result(await AdminPayments(db).Refund(paymentId, new RefundDto
        {
            Amount = 100m, IdempotencyKey = "refund-part-1", Reason = "partial"
        }));
        Assert.Equal(200, r1);
        var p1 = r1b!.Value.GetProperty("payment");
        Assert.Equal("PartiallyRefunded", p1.GetProperty("status").GetString());
        Assert.Equal(100m, p1.GetProperty("refundedAmount").GetDecimal());
        Assert.Equal(price - 100m, p1.GetProperty("refundableAmount").GetDecimal());
        Assert.False(r1b.Value.GetProperty("replayed").GetBoolean());

        // Replay with same key + amount → 200 and no extra refund; same key different amount → 409.
        var (r1Replay, rr) = await Result(await AdminPayments(db).Refund(paymentId, new RefundDto
        {
            Amount = 100m, IdempotencyKey = "refund-part-1"
        }));
        Assert.Equal(200, r1Replay);
        Assert.True(rr!.Value.GetProperty("replayed").GetBoolean());
        Assert.Equal(100m, rr.Value.GetProperty("payment").GetProperty("refundedAmount").GetDecimal());
        Assert.Equal(409, (await Result(await AdminPayments(db).Refund(paymentId, new RefundDto
        {
            Amount = 50m, IdempotencyKey = "refund-part-1"
        }))).Status);
        Assert.Equal(1, await db.PaymentRefunds.CountAsync(r => r.PaymentID == paymentId));

        // Still paid (partially): cannot cancel yet; reports net the refund.
        Assert.Equal(400, (await Result(await Appointments(db, PatientUserId, "Patient")
            .ChangeStatus(apptId, new StatusDto { Status = "Cancelled" }))).Status);
        var (_, rep) = await Result(await Admin(db).Reports());
        Assert.Equal(price - 100m, rep!.Value.GetProperty("revenue").GetDecimal());
        Assert.Equal(100m, rep.Value.GetProperty("refundedTotal").GetDecimal());

        // Refunding more than the remaining amount is rejected.
        Assert.Equal(400, (await Result(await AdminPayments(db).Refund(paymentId, new RefundDto
        {
            Amount = price - 100m + 1m
        }))).Status);

        // Full refund of the remainder
        var (r2, r2b) = await Result(await AdminPayments(db).Refund(paymentId, new RefundDto
        {
            Amount = price - 100m, IdempotencyKey = "refund-rest-2"
        }));
        Assert.Equal(200, r2);
        var p2 = r2b!.Value.GetProperty("payment");
        Assert.Equal("Refunded", p2.GetProperty("status").GetString());
        Assert.Equal(0m, p2.GetProperty("refundableAmount").GetDecimal());
        Assert.Equal(2, await db.PaymentRefunds.CountAsync(r => r.PaymentID == paymentId));

        // Nothing left to refund.
        Assert.Equal(400, (await Result(await AdminPayments(db).Refund(paymentId, new RefundDto { Amount = 1m, IdempotencyKey = "refund-after-full" }))).Status);

        // After full refund, the booking is effectively unpaid and may be cancelled by the patient.
        var (cancel, cb) = await Result(await Appointments(db, PatientUserId, "Patient")
            .ChangeStatus(apptId, new StatusDto { Status = "Cancelled" }));
        Assert.Equal(200, cancel);
        Assert.Equal("Cancelled", cb!.Value.GetProperty("status").GetString());

        // Pending (never paid) payments cannot be refunded.
        var date5 = CairoTime.Today.AddDays(5);
        var (_, holdId, holdBody) = await BookOnline(db, date5, 14 * 60);
        var holdPaymentId = holdBody.GetProperty("paymentId").GetInt32();
        Assert.True(holdPaymentId > 0);
        Assert.Equal(400, (await Result(await AdminPayments(db).Refund(holdPaymentId, new RefundDto { Amount = 10m, IdempotencyKey = "refund-hold-pay" }))).Status);

        // Admin ledger lists payments with refund amounts.
        var (ledger, ledgerBody) = await Result(await AdminPayments(db).List(null, null));
        Assert.Equal(200, ledger);
        Assert.Contains(ledgerBody!.Value.GetProperty("payments").EnumerateArray(),
            p => p.GetProperty("paymentId").GetInt32() == paymentId
                 && p.GetProperty("status").GetString() == "Refunded");
    }
}
