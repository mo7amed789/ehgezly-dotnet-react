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
        b.Entity<ClinicPaymentPolicy>().ToTable(t => t.HasCheckConstraint("CK_ClinicPaymentPolicies_Amounts",
            "\"FixedDepositMinor\" >= 0 AND \"Version\" > 0 AND \"Currency\" = 'EGP'"));
        b.Entity<AppointmentFinancialTerms>().HasKey(x => x.AppointmentID);
        b.Entity<AppointmentFinancialTerms>().HasOne<Appointment>().WithOne(x => x.FinancialTerms)
            .HasForeignKey<AppointmentFinancialTerms>(x => x.AppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AppointmentFinancialTerms>().HasOne<ClinicPaymentPolicy>().WithMany().HasForeignKey(x => x.PaymentPolicyId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AppointmentFinancialTerms>().ToTable(t => t.HasCheckConstraint("CK_AppointmentFinancialTerms_Amounts",
            "\"ConsultationAmountMinor\" > 0 AND \"RequiredOnlineAmountMinor\" >= 0 AND \"RequiredOnlineAmountMinor\" <= \"ConsultationAmountMinor\" AND \"Currency\" = 'EGP'"));
        b.Entity<PaymentAttempt>().HasOne<Appointment>().WithMany().HasForeignKey(x => x.AppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentAttempt>().HasOne<Payment>().WithMany().HasForeignKey(x => x.PaymentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentAttempt>().HasIndex(x => x.MerchantReference).IsUnique();
        b.Entity<PaymentAttempt>().HasIndex(x => x.IdempotencyKey).IsUnique();
        b.Entity<PaymentAttempt>().HasIndex(x => new { x.Provider, x.ProviderTransactionReference }).IsUnique();
        b.Entity<PaymentAttempt>().HasIndex(x => new { x.Provider, x.ProviderOrderReference }).IsUnique();
        b.Entity<PaymentAttempt>().HasIndex(x => new { x.AppointmentID, x.Purpose }).IsUnique()
            .HasFilter("\"Status\" IN ('Created','Pending','RequiresReconciliation')");
        b.Entity<PaymentAttempt>().ToTable(t => t.HasCheckConstraint("CK_PaymentAttempts_Amount", "\"AmountMinor\" > 0 AND \"Currency\" = 'EGP'"));
        b.Entity<PaymentProviderEvent>().HasOne<PaymentAttempt>().WithMany().HasForeignKey(x => x.PaymentAttemptId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentProviderEvent>().HasIndex(x => new { x.Provider, x.ProviderEventReference }).IsUnique();
        b.Entity<PaymentRefundRequest>().HasOne<Payment>().WithMany().HasForeignKey(x => x.PaymentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentRefundRequest>().HasOne<PaymentRefund>().WithMany().HasForeignKey(x => x.RefundID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentRefundRequest>().HasIndex(x => x.IdempotencyKey).IsUnique();
        b.Entity<PaymentRefundRequest>().HasIndex(x => new { x.Provider, x.ProviderRefundReference }).IsUnique();
        b.Entity<PaymentRefundRequest>().ToTable(t => t.HasCheckConstraint("CK_PaymentRefundRequests_Amount", "\"AmountMinor\" > 0 AND \"Currency\" = 'EGP'"));
    }
}
