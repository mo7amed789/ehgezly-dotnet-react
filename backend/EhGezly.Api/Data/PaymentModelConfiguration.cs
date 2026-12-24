using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Data;

public partial class PaymentModelConfiguration
{
    public static void Configure(ModelBuilder b)
    {
        b.Entity<ClinicPaymentPolicy>().HasOne<Clinic>().WithMany().HasForeignKey(x => x.ClinicID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicPaymentPolicy>().HasIndex(x => new { x.ClinicID, x.Version }).IsUnique();
        b.Entity<ClinicPaymentPolicy>().HasIndex(x => x.ClinicID).IsUnique().HasFilter("\"IsActive\" = 1");
        b.Entity<ClinicPaymentPolicy>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_ClinicPaymentPolicies_Amounts",
                "\"FixedDepositMinor\" >= 0 AND \"Version\" > 0 AND \"Currency\" = 'EGP'");
            t.HasCheckConstraint("CK_ClinicPaymentPolicies_Model",
                "\"CollectionModel\" IN ('PlatformFullAmount','ClinicDirect','BookingDeposit') AND \"DepositCalculationType\" IN ('FixedAmount','Percentage','None')");
        });
        b.Entity<AppointmentFinancialTerms>().HasKey(x => x.AppointmentID);
        b.Entity<AppointmentFinancialTerms>().HasOne<Appointment>().WithOne(x => x.FinancialTerms)
            .HasForeignKey<AppointmentFinancialTerms>(x => x.AppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AppointmentFinancialTerms>().HasOne<ClinicPaymentPolicy>().WithMany().HasForeignKey(x => x.PaymentPolicyId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AppointmentFinancialTerms>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_AppointmentFinancialTerms_Amounts",
                "\"ConsultationAmountMinor\" > 0 AND \"RequiredOnlineAmountMinor\" >= 0 AND \"RequiredOnlineAmountMinor\" <= \"ConsultationAmountMinor\" AND \"Currency\" = 'EGP'");
            t.HasCheckConstraint("CK_AppointmentFinancialTerms_Model",
                "\"CollectionModel\" IN ('PlatformFullAmount','ClinicDirect','BookingDeposit') AND \"DepositCalculationType\" IN ('FixedAmount','Percentage','None')");
        });
        b.Entity<PaymentAttempt>().HasOne<Appointment>().WithMany().HasForeignKey(x => x.AppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentAttempt>().HasOne<Payment>().WithMany().HasForeignKey(x => x.PaymentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentAttempt>().HasIndex(x => x.MerchantReference).IsUnique();
        b.Entity<PaymentAttempt>().HasIndex(x => x.IdempotencyKey).IsUnique();
        b.Entity<PaymentAttempt>().HasIndex(x => new { x.Provider, x.ProviderTransactionReference }).IsUnique()
            .HasFilter("\"ProviderTransactionReference\" IS NOT NULL");
        b.Entity<PaymentAttempt>().HasIndex(x => new { x.Provider, x.ProviderOrderReference }).IsUnique()
            .HasFilter("\"ProviderOrderReference\" IS NOT NULL");
        b.Entity<PaymentAttempt>().HasIndex(x => new { x.AppointmentID, x.Purpose }).IsUnique()
            .HasFilter("\"Status\" IN ('Created','Pending')"); // RequiresReconciliation rows are evidence; several may coexist
        b.Entity<PaymentAttempt>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_PaymentAttempts_Amount", "\"AmountMinor\" > 0 AND \"Currency\" = 'EGP'");
            t.HasCheckConstraint("CK_PaymentAttempts_Purpose",
                "\"Purpose\" IN ('FullPayment','BookingDeposit','ClinicBalance')");
            t.HasCheckConstraint("CK_PaymentAttempts_Status",
                "\"Status\" IN ('Created','Pending','Succeeded','Failed','Unknown','RequiresReconciliation','Cancelled','Expired')");
            t.HasCheckConstraint("CK_PaymentAttempts_Reconciliation",
                "\"ReconciliationStatus\" IN ('Clear','PendingReview')");
        });
        b.Entity<PaymentProviderEvent>().HasOne<PaymentAttempt>().WithMany().HasForeignKey(x => x.PaymentAttemptId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentProviderEvent>().HasIndex(x => new { x.Provider, x.ProviderEventReference }).IsUnique();
        b.Entity<PaymentRefundRequest>().HasOne<Payment>().WithMany().HasForeignKey(x => x.PaymentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentRefundRequest>().HasOne<PaymentRefund>().WithMany().HasForeignKey(x => x.RefundID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentRefundRequest>().HasIndex(x => x.IdempotencyKey).IsUnique();
        b.Entity<PaymentRefundRequest>().HasIndex(x => new { x.Provider, x.ProviderRefundReference }).IsUnique()
            .HasFilter("\"ProviderRefundReference\" IS NOT NULL");
        b.Entity<PaymentRefundRequest>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_PaymentRefundRequests_Amount", "\"AmountMinor\" > 0 AND \"Currency\" = 'EGP'");
            t.HasCheckConstraint("CK_PaymentRefundRequests_Status",
                "\"Status\" IN ('RefundPending','Unknown','ProviderConfirmed','Refunded','Failed')");
        });
        // Value-list + shape guards (H8/M4). SQLite-only model (SQL Server unsupported).
        b.Entity<PaymentAttempt>().Property(x => x.Purpose).HasMaxLength(40).IsRequired();
        b.Entity<PaymentAttempt>().Property(x => x.Provider).HasMaxLength(40).IsRequired();
        b.Entity<PaymentAttempt>().Property(x => x.MerchantReference).HasMaxLength(200).IsRequired();
        b.Entity<PaymentAttempt>().Property(x => x.IdempotencyKey).HasMaxLength(200).IsRequired();
        b.Entity<PaymentAttempt>().Property(x => x.Status).HasMaxLength(32).IsRequired();
        b.Entity<PaymentAttempt>().Property(x => x.ResolveReason).HasMaxLength(300);
        b.Entity<PaymentAttempt>().HasOne<User>().WithMany().HasForeignKey(x => x.ActorUserId)
            .OnDelete(DeleteBehavior.SetNull);
        b.Entity<PaymentAttempt>().HasOne<User>().WithMany().HasForeignKey(x => x.ResolvedByUserId)
            .OnDelete(DeleteBehavior.SetNull);
        b.Entity<PaymentAttempt>().HasIndex(x => x.ActorUserId);
        b.Entity<PaymentRefundRequest>().HasOne<User>().WithMany().HasForeignKey(x => x.ActorUserId)
            .OnDelete(DeleteBehavior.SetNull);
        b.Entity<PaymentRefundRequest>().HasIndex(x => x.ActorUserId);
        b.Entity<PaymentRefundRequest>().Property(x => x.IdempotencyKey).HasMaxLength(200).IsRequired();
        b.Entity<PaymentRefundRequest>().Property(x => x.Status).HasMaxLength(32).IsRequired();
        b.Entity<PaymentProviderEvent>().ToTable(t =>
            t.HasCheckConstraint("CK_PaymentProviderEvents_Amount", "\"AmountMinor\" >= 0"));
    }
}
