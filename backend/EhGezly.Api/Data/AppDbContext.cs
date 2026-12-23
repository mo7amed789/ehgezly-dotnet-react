using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace EhGezly.Api.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Gender> Genders => Set<Gender>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Specialization> Specializations => Set<Specialization>();
    public DbSet<BookingStatus> BookingStatuses => Set<BookingStatus>();
    public DbSet<PaymentMethod> PaymentMethods => Set<PaymentMethod>();
    public DbSet<PaymentStatus> PaymentStatuses => Set<PaymentStatus>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<Doctor> Doctors => Set<Doctor>();
    public DbSet<Patient> Patients => Set<Patient>();
    public DbSet<Receptionist> Receptionists => Set<Receptionist>();
    public DbSet<Clinic> Clinics => Set<Clinic>();
    public DbSet<DoctorClinic> DoctorClinics => Set<DoctorClinic>();
    public DbSet<ClinicReceptionist> ClinicReceptionists => Set<ClinicReceptionist>();
    public DbSet<DoctorSchedule> DoctorSchedules => Set<DoctorSchedule>();
    public DbSet<DoctorScheduleException> DoctorScheduleExceptions => Set<DoctorScheduleException>();
    public DbSet<DoctorSession> DoctorSessions => Set<DoctorSession>();
    public DbSet<Appointment> Appointments => Set<Appointment>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<AppointmentStatusHistory> AppointmentStatusHistory => Set<AppointmentStatusHistory>();
    public DbSet<Review> Reviews => Set<Review>();
    public DbSet<PaymentRefund> PaymentRefunds => Set<PaymentRefund>();
    public DbSet<ContactMessage> ContactMessages => Set<ContactMessage>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<NotificationOutbox> NotificationOutbox => Set<NotificationOutbox>();
    public DbSet<NotificationPreference> NotificationPreferences => Set<NotificationPreference>();
    public DbSet<ClinicPaymentPolicy> ClinicPaymentPolicies => Set<ClinicPaymentPolicy>();
    public DbSet<AppointmentFinancialTerms> AppointmentFinancialTerms => Set<AppointmentFinancialTerms>();
    public DbSet<PaymentAttempt> PaymentAttempts => Set<PaymentAttempt>();
    public DbSet<PaymentProviderEvent> PaymentProviderEvents => Set<PaymentProviderEvent>();
    public DbSet<PaymentRefundRequest> PaymentRefundRequests => Set<PaymentRefundRequest>();
    public DbSet<SessionQueue> SessionQueues => Set<SessionQueue>();
    public DbSet<QueueEntry> QueueEntries => Set<QueueEntry>();
    public DbSet<QueueDisplayDevice> QueueDisplayDevices => Set<QueueDisplayDevice>();
    public DbSet<CareCase> CareCases => Set<CareCase>();
    public DbSet<CareCaseHistory> CareCaseHistories => Set<CareCaseHistory>();
    public DbSet<CareCaseMilestone> CareCaseMilestones => Set<CareCaseMilestone>();
    public DbSet<CareCaseEncounterLink> CareCaseEncounterLinks => Set<CareCaseEncounterLink>();
    public DbSet<CareCaseNoteLink> CareCaseNoteLinks => Set<CareCaseNoteLink>();
    public DbSet<ClinicalNote> ClinicalNotes => Set<ClinicalNote>();
    public DbSet<ClinicalNoteAddendum> ClinicalNoteAddenda => Set<ClinicalNoteAddendum>();
    public DbSet<CareFollowUp> CareFollowUps => Set<CareFollowUp>();
    public DbSet<CareFollowUpEvent> CareFollowUpEvents => Set<CareFollowUpEvent>();

    // Append-only protection at the application layer: audit rows may be inserted, never updated
    // or deleted through the DbContext. (Direct SQL/file access is outside this guard — see docs.)
    private void GuardAuditLogsAppendOnly()
    {
        if (ChangeTracker.Entries<AppointmentFinancialTerms>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Booking financial terms are immutable.");
        if (ChangeTracker.Entries<ClinicalNote>().Any(e => e.State == EntityState.Deleted ||
            e.State == EntityState.Modified &&
            (string.Equals((string?)e.Property(nameof(ClinicalNote.Status)).OriginalValue, ClinicalNoteStates.Finalized, StringComparison.Ordinal) ||
             e.Entity.Status == ClinicalNoteStates.Finalized && e.Properties.Any(p => p.IsModified &&
                p.Metadata.Name is nameof(ClinicalNote.Body) or nameof(ClinicalNote.AppointmentId) or
                    nameof(ClinicalNote.PatientId) or nameof(ClinicalNote.ClinicId) or nameof(ClinicalNote.DoctorId) or
                    nameof(ClinicalNote.AuthorUserId)))))
            throw new InvalidOperationException("Finalized clinical notes are immutable.");
        if (ChangeTracker.Entries<ClinicalNoteAddendum>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Clinical note addenda are append-only.");
        foreach (var entry in ChangeTracker.Entries<ClinicPaymentPolicy>())
            if (entry.State == EntityState.Deleted || (entry.State == EntityState.Modified &&
                entry.Properties.Any(p => p.IsModified && p.Metadata.Name != nameof(ClinicPaymentPolicy.IsActive))))
                throw new InvalidOperationException("Payment policies are versioned, not edited.");
        foreach (var entry in ChangeTracker.Entries<AuditLog>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException(
                    "Audit logs are append-only and cannot be modified or deleted.");
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        GuardAuditLogsAppendOnly();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        GuardAuditLogsAppendOnly();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        // Keys (V2.1 naming)
        b.Entity<Gender>().HasKey(x => x.GenderID);
        b.Entity<Role>().HasKey(x => x.RoleID);
        b.Entity<Specialization>().HasKey(x => x.SpecializationID);
        b.Entity<BookingStatus>().HasKey(x => x.BookingStatusID);
        b.Entity<PaymentMethod>().HasKey(x => x.PaymentMethodID);
        b.Entity<PaymentStatus>().HasKey(x => x.PaymentStatusID);
        b.Entity<User>().HasKey(x => x.UserID);
        b.Entity<Doctor>().HasKey(x => x.DoctorID);
        b.Entity<Patient>().HasKey(x => x.PatientID);
        b.Entity<Receptionist>().HasKey(x => x.ReceptionistID);
        b.Entity<Clinic>().HasKey(x => x.ClinicID);
        b.Entity<DoctorSchedule>().HasKey(x => x.ScheduleID);
        b.Entity<DoctorScheduleException>().HasKey(x => x.ExceptionID);
        b.Entity<DoctorSession>().HasKey(x => x.SessionID);
        b.Entity<Appointment>().HasKey(x => x.AppointmentID);
        b.Entity<SessionQueue>().HasKey(x => x.Id);
        b.Entity<QueueEntry>().HasKey(x => x.Id);
        b.Entity<Payment>().HasKey(x => x.PaymentID);
        b.Entity<Notification>().HasKey(x => x.NotificationID);
        b.Entity<NotificationOutbox>().HasKey(x => x.Id);
        b.Entity<NotificationOutbox>().Property(x => x.EventType).HasMaxLength(80).IsRequired();
        b.Entity<NotificationOutbox>().Property(x => x.Channel).HasMaxLength(20).IsRequired();
        b.Entity<NotificationOutbox>().Property(x => x.TemplateKey).HasMaxLength(80).IsRequired();
        b.Entity<NotificationOutbox>().Property(x => x.Language).HasMaxLength(5).IsRequired();
        b.Entity<NotificationOutbox>().Property(x => x.PayloadJson).HasMaxLength(4000).IsRequired();
        b.Entity<NotificationOutbox>().Property(x => x.DeduplicationKey).HasMaxLength(220);
        b.Entity<NotificationOutbox>().Property(x => x.Status).HasMaxLength(20).IsRequired();
        b.Entity<NotificationOutbox>().Property(x => x.LastErrorCode).HasMaxLength(80);
        b.Entity<NotificationOutbox>().Property(x => x.CorrelationId).HasMaxLength(64);
        b.Entity<NotificationOutbox>().HasIndex(x => new { x.Status, x.AvailableAtUtc });
        b.Entity<NotificationOutbox>().HasIndex(x => x.LeaseExpiresAtUtc);
        b.Entity<NotificationOutbox>().HasIndex(x => x.RecipientUserID);
        b.Entity<NotificationOutbox>().HasIndex(x => x.DeduplicationKey).IsUnique()
            .HasFilter(Database.IsSqlServer() ? "[DeduplicationKey] IS NOT NULL" : "\"DeduplicationKey\" IS NOT NULL");

        b.Entity<NotificationPreference>().HasKey(x => x.UserID);
        b.Entity<NotificationPreference>().Property(x => x.PreferredLanguage).HasMaxLength(5).IsRequired();
        b.Entity<NotificationPreference>().HasIndex(x => x.UserID).IsUnique();
        b.Entity<AppointmentStatusHistory>().HasKey(x => x.HistoryID);
        b.Entity<Review>().HasKey(x => x.ReviewID);
        b.Entity<PaymentRefund>().HasKey(x => x.RefundID);
        b.Entity<ContactMessage>().HasKey(x => x.ContactMessageID);
        b.Entity<CareCase>().HasKey(x => x.Id);
        b.Entity<CareCaseHistory>().HasKey(x => x.Id);
        b.Entity<CareCaseMilestone>().HasKey(x => x.Id);
        b.Entity<CareCaseEncounterLink>().HasKey(x => x.Id);
        b.Entity<CareCaseNoteLink>().HasKey(x => x.Id);
        b.Entity<ClinicalNote>().HasKey(x => x.Id);
        b.Entity<ClinicalNoteAddendum>().HasKey(x => x.Id);
        b.Entity<CareFollowUp>().HasKey(x => x.Id);
        b.Entity<CareFollowUpEvent>().HasKey(x => x.Id);

        // Audit trail (Round 3 Task A): append-only, no FK to Users so deletion/deactivation of an
        // actor never cascades or blocks history. Composite entity lookup index + filter indexes.
        b.Entity<AuditLog>().HasKey(x => x.Id);
        b.Entity<AuditLog>().Property(x => x.OccurredAtUtc).IsRequired();
        b.Entity<AuditLog>().Property(x => x.ActorRole).HasMaxLength(64).IsRequired();
        b.Entity<AuditLog>().Property(x => x.Action).HasMaxLength(80).IsRequired();
        b.Entity<AuditLog>().Property(x => x.EntityType).HasMaxLength(60).IsRequired();
        b.Entity<AuditLog>().Property(x => x.EntityId).HasMaxLength(64);
        b.Entity<AuditLog>().Property(x => x.Outcome).HasMaxLength(20).IsRequired();
        b.Entity<AuditLog>().Property(x => x.CorrelationId).HasMaxLength(64).IsRequired();
        b.Entity<AuditLog>().Property(x => x.IpAddress).HasMaxLength(64);
        b.Entity<AuditLog>().Property(x => x.DetailsJson).HasMaxLength(2000);
        b.Entity<AuditLog>().HasIndex(x => x.OccurredAtUtc);
        b.Entity<AuditLog>().HasIndex(x => x.ActorUserId);
        b.Entity<AuditLog>().HasIndex(x => x.Action);
        b.Entity<AuditLog>().HasIndex(x => new { x.EntityType, x.EntityId });

        // Composite keys
        b.Entity<UserRole>().HasKey(x => new { x.UserID, x.RoleID });
        b.Entity<DoctorClinic>().HasKey(x => new { x.DoctorID, x.ClinicID });
        b.Entity<ClinicReceptionist>().HasKey(x => new { x.ClinicID, x.ReceptionistID });

        // Uniques from V2.1
        b.Entity<Gender>().HasIndex(x => x.GenderName).IsUnique();
        b.Entity<Role>().HasIndex(x => x.RoleName).IsUnique();
        b.Entity<Specialization>().HasIndex(x => x.Name).IsUnique();
        b.Entity<BookingStatus>().HasIndex(x => x.StatusName).IsUnique();
        b.Entity<PaymentMethod>().HasIndex(x => x.MethodName).IsUnique();
        b.Entity<PaymentStatus>().HasIndex(x => x.StatusName).IsUnique();
        b.Entity<User>().HasIndex(x => x.Email).IsUnique();
        b.Entity<User>().HasIndex(x => x.Phone).IsUnique();
        b.Entity<Doctor>().HasIndex(x => x.UserID).IsUnique();
        b.Entity<Receptionist>().HasIndex(x => x.UserID).IsUnique();
        b.Entity<Review>().HasIndex(x => x.AppointmentID).IsUnique();
        b.Entity<PaymentRefund>().HasIndex(x => x.IdempotencyKey).IsUnique()
            .HasFilter(Database.IsSqlServer()
                ? "[IdempotencyKey] IS NOT NULL"
                : "\"IdempotencyKey\" IS NOT NULL");
        b.Entity<PaymentRefund>().Property(x => x.Amount).HasPrecision(10, 2);

        // One Self patient profile per owner (filtered unique, as in V2.1)
        b.Entity<Patient>().HasIndex(x => x.OwnerUserID).IsUnique()
            .HasFilter(Database.IsSqlServer()
                ? "[RelationshipType] = N'Self' AND [OwnerUserID] IS NOT NULL"
                : "\"RelationshipType\" = 'Self' AND \"OwnerUserID\" IS NOT NULL");

        // Anti-double-booking: same doctor + date + start time while occupying
        b.Entity<Appointment>().HasIndex(x => new { x.DoctorID, x.AppointmentDate, x.AppointmentTime })
            .IsUnique()
            .HasFilter(Database.IsSqlServer()
                ? "[BookingStatusID] IN (1, 2, 3, 4)"
                : "\"BookingStatusID\" IN (1, 2, 3, 4)");

        b.Entity<SessionQueue>().HasIndex(x => x.DoctorSessionId).IsUnique();
        b.Entity<SessionQueue>().Property(x => x.Status).HasMaxLength(20).IsRequired();
        b.Entity<SessionQueue>().Property(x => x.DisplayRoomLabel).HasMaxLength(40);
        b.Entity<QueueEntry>().Property(x => x.Status).HasMaxLength(24).IsRequired();
        b.Entity<QueueEntry>().HasIndex(x => new { x.SessionQueueId, x.TicketNumber }).IsUnique();
        b.Entity<QueueEntry>().HasIndex(x => x.AppointmentId).IsUnique();
        b.Entity<QueueEntry>().HasIndex(x => new { x.SessionQueueId, x.Status, x.TicketNumber });
        b.Entity<QueueEntry>().HasIndex(x => new { x.DoctorId, x.Status }).IsUnique()
            .HasFilter(Database.IsSqlServer() ? "[Status] IN (N'Called', N'InConsultation')" : "\"Status\" IN ('Called', 'InConsultation')");

        // Round 6E: session-scoped waiting-room display devices. Only hashes of pairing codes
        // and opaque display tokens are stored; raw credentials never reach the database.
        b.Entity<QueueDisplayDevice>().HasKey(x => x.Id);
        b.Entity<QueueDisplayDevice>().Property(x => x.Label).HasMaxLength(60);
        b.Entity<QueueDisplayDevice>().Property(x => x.PairingCodeHash).HasMaxLength(64).IsRequired();
        b.Entity<QueueDisplayDevice>().Property(x => x.TokenHash).HasMaxLength(64);
        b.Entity<QueueDisplayDevice>().HasIndex(x => x.PairingCodeHash).IsUnique();
        b.Entity<QueueDisplayDevice>().HasIndex(x => x.TokenHash).IsUnique()
            .HasFilter(Database.IsSqlServer() ? "[TokenHash] IS NOT NULL" : "\"TokenHash\" IS NOT NULL");
        b.Entity<QueueDisplayDevice>().HasIndex(x => x.DoctorSessionId);

        b.Entity<CareCase>().Property(x => x.Label).HasMaxLength(120).IsRequired();
        b.Entity<CareCase>().Property(x => x.Priority).HasMaxLength(24).IsRequired()
            .HasDefaultValue(CareCasePriorities.Routine);
        b.Entity<CareCase>().Property(x => x.Summary).HasMaxLength(4000).IsRequired();
        b.Entity<CareCase>().Property(x => x.OngoingPlan).HasMaxLength(4000).IsRequired();
        b.Entity<CareCase>().Property(x => x.ClosedOutcome).HasMaxLength(2000);
        b.Entity<CareCase>().Property(x => x.Status).HasMaxLength(16).IsRequired();
        b.Entity<CareCase>().Property(x => x.Version).HasDefaultValue(1L).IsConcurrencyToken();
        b.Entity<CareCase>().HasIndex(x => new { x.PatientId, x.ClinicId, x.DoctorId, x.Status });
        b.Entity<CareCase>().HasIndex(x => new { x.DoctorId, x.ClinicId, x.Status, x.UpdatedAtUtc });
        b.Entity<CareCaseHistory>().Property(x => x.EventType).HasMaxLength(32).IsRequired();
        b.Entity<CareCaseHistory>().Property(x => x.FromStatus).HasMaxLength(24);
        b.Entity<CareCaseHistory>().Property(x => x.ToStatus).HasMaxLength(24);
        b.Entity<CareCaseHistory>().Property(x => x.FromPriority).HasMaxLength(24);
        b.Entity<CareCaseHistory>().Property(x => x.ToPriority).HasMaxLength(24);
        b.Entity<CareCaseHistory>().Property(x => x.Outcome).HasMaxLength(2000);
        b.Entity<CareCaseHistory>().HasIndex(x => new { x.CareCaseId, x.CreatedAtUtc });
        b.Entity<CareCaseMilestone>().Property(x => x.Title).HasMaxLength(200).IsRequired();
        b.Entity<CareCaseMilestone>().Property(x => x.Description).HasMaxLength(1000);
        b.Entity<CareCaseMilestone>().Property(x => x.Status).HasMaxLength(16).IsRequired();
        b.Entity<CareCaseMilestone>().HasIndex(x => new { x.CareCaseId, x.Status, x.TargetDate });
        b.Entity<CareCaseEncounterLink>().HasIndex(x => new { x.CareCaseId, x.AppointmentId }).IsUnique();
        b.Entity<CareCaseEncounterLink>().HasIndex(x => x.AppointmentId);
        b.Entity<CareCaseNoteLink>().HasIndex(x => new { x.CareCaseId, x.ClinicalNoteId }).IsUnique();
        b.Entity<CareCaseNoteLink>().HasIndex(x => x.ClinicalNoteId);
        b.Entity<ClinicalNote>().Property(x => x.Body).HasMaxLength(20000).IsRequired();
        b.Entity<ClinicalNote>().Property(x => x.Status).HasMaxLength(16).IsRequired();
        b.Entity<ClinicalNote>().Property(x => x.Version).IsConcurrencyToken();
        b.Entity<ClinicalNote>().HasIndex(x => x.AppointmentId).IsUnique();
        b.Entity<ClinicalNote>().HasIndex(x => new { x.PatientId, x.ClinicId, x.DoctorId, x.CreatedAtUtc });
        b.Entity<ClinicalNoteAddendum>().Property(x => x.Body).HasMaxLength(20000).IsRequired();
        b.Entity<ClinicalNoteAddendum>().HasIndex(x => new { x.ClinicalNoteId, x.CreatedAtUtc });
        b.Entity<CareFollowUp>().Property(x => x.Plan).HasMaxLength(1000).IsRequired();
        b.Entity<CareFollowUp>().Property(x => x.Status).HasMaxLength(24).IsRequired();
        b.Entity<CareFollowUp>().Property(x => x.LastMissedKind).HasMaxLength(16);
        b.Entity<CareFollowUp>().HasIndex(x => new { x.DoctorId, x.ClinicId, x.Status, x.DueAtUtc });
        b.Entity<CareFollowUp>().HasIndex(x => x.LastMissedAppointmentId);
        b.Entity<CareFollowUpEvent>().Property(x => x.EventType).HasMaxLength(32).IsRequired();
        b.Entity<CareFollowUpEvent>().Property(x => x.FromStatus).HasMaxLength(24);
        b.Entity<CareFollowUpEvent>().Property(x => x.ToStatus).HasMaxLength(24);
        b.Entity<CareFollowUpEvent>().HasIndex(x => new { x.CareFollowUpId, x.CreatedAtUtc });

        // One outstanding settlement per obligation, plus transaction-level total balance guards.
        b.Entity<Payment>().HasIndex(x => new { x.AppointmentID, x.Purpose }).IsUnique()
            .HasFilter(Database.IsSqlServer()
                ? "[PaymentStatusID] IN (2, 6)"
                : "\"PaymentStatusID\" IN (2, 6)");
        PaymentModelConfiguration.Configure(b);

        // Relationships
        b.Entity<UserRole>().HasOne(x => x.User).WithMany(u => u.UserRoles).HasForeignKey(x => x.UserID);
        b.Entity<UserRole>().HasOne(x => x.Role).WithMany().HasForeignKey(x => x.RoleID);
        b.Entity<User>().HasOne(x => x.Gender).WithMany().HasForeignKey(x => x.GenderID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<Doctor>().HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserID);
        b.Entity<Doctor>().HasOne(x => x.Specialization).WithMany().HasForeignKey(x => x.SpecializationID);
        b.Entity<Patient>().HasOne(x => x.OwnerUser).WithMany().HasForeignKey(x => x.OwnerUserID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<Patient>().HasOne(x => x.Gender).WithMany().HasForeignKey(x => x.GenderID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<Receptionist>().HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserID);
        b.Entity<DoctorClinic>().HasOne(x => x.Doctor).WithMany(d => d.DoctorClinics).HasForeignKey(x => x.DoctorID);
        b.Entity<DoctorClinic>().HasOne(x => x.Clinic).WithMany().HasForeignKey(x => x.ClinicID);
        b.Entity<ClinicReceptionist>().HasOne(x => x.Clinic).WithMany().HasForeignKey(x => x.ClinicID);
        b.Entity<ClinicReceptionist>().HasOne(x => x.Receptionist)
            .WithMany(r => r.ClinicReceptionists).HasForeignKey(x => x.ReceptionistID);

        // Composite FKs to DoctorClinics (DoctorID, ClinicID) — as in V2.1
        b.Entity<DoctorSchedule>().HasOne(x => x.DoctorClinic).WithMany()
            .HasForeignKey(x => new { x.DoctorID, x.ClinicID });
        b.Entity<DoctorScheduleException>().HasOne(x => x.DoctorClinic).WithMany()
            .HasForeignKey(x => new { x.DoctorID, x.ClinicID });
        b.Entity<DoctorSession>().HasOne(x => x.DoctorClinic).WithMany()
            .HasForeignKey(x => new { x.DoctorID, x.ClinicID });
        b.Entity<DoctorSession>().HasOne(x => x.Schedule).WithMany()
            .HasForeignKey(x => x.ScheduleID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Appointment>().HasOne(x => x.DoctorClinic).WithMany()
            .HasForeignKey(x => new { x.DoctorID, x.ClinicID });
        b.Entity<Appointment>().HasOne(x => x.Session).WithMany()
            .HasForeignKey(x => x.SessionID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<SessionQueue>().HasOne(x => x.DoctorSession).WithOne(x => x.Queue)
            .HasForeignKey<SessionQueue>(x => x.DoctorSessionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<QueueDisplayDevice>().HasOne(x => x.DoctorSession).WithMany()
            .HasForeignKey(x => x.DoctorSessionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<QueueEntry>().HasOne(x => x.SessionQueue).WithMany(x => x.Entries)
            .HasForeignKey(x => x.SessionQueueId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<QueueEntry>().HasOne(x => x.Appointment).WithOne()
            .HasForeignKey<QueueEntry>(x => x.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Appointment>().HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientID);
        b.Entity<Appointment>().HasOne(x => x.BookedByUser).WithMany().HasForeignKey(x => x.BookedByUserID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<Appointment>().HasOne(x => x.BookingStatus).WithMany().HasForeignKey(x => x.BookingStatusID);
        b.Entity<Appointment>().HasOne(x => x.RescheduledFromAppointment).WithMany()
            .HasForeignKey(x => x.RescheduledFromAppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCase>().HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCase>().HasOne(x => x.Clinic).WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCase>().HasOne(x => x.Doctor).WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCase>().HasOne(x => x.SourceAppointment).WithMany().HasForeignKey(x => x.SourceAppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseHistory>().HasOne(x => x.CareCase).WithMany(x => x.History).HasForeignKey(x => x.CareCaseId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseMilestone>().HasOne(x => x.CareCase).WithMany(x => x.Milestones).HasForeignKey(x => x.CareCaseId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseMilestone>().HasOne(x => x.LinkedAppointment).WithMany().HasForeignKey(x => x.LinkedAppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseEncounterLink>().HasOne(x => x.CareCase).WithMany(x => x.EncounterLinks).HasForeignKey(x => x.CareCaseId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseEncounterLink>().HasOne(x => x.Appointment).WithMany().HasForeignKey(x => x.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseNoteLink>().HasOne(x => x.CareCase).WithMany(x => x.NoteLinks).HasForeignKey(x => x.CareCaseId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseNoteLink>().HasOne(x => x.ClinicalNote).WithMany().HasForeignKey(x => x.ClinicalNoteId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne<Patient>().WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne(x => x.Clinic).WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne<Doctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne(x => x.Appointment).WithMany().HasForeignKey(x => x.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne(x => x.CareCase).WithMany().HasForeignKey(x => x.CareCaseId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNoteAddendum>().HasOne(x => x.ClinicalNote).WithMany(x => x.Addenda).HasForeignKey(x => x.ClinicalNoteId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.CareCase).WithMany().HasForeignKey(x => x.CareCaseId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.Clinic).WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne<Doctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.SourceAppointment).WithMany().HasForeignKey(x => x.SourceAppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.BookedAppointment).WithMany().HasForeignKey(x => x.BookedAppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.LastMissedAppointment).WithMany().HasForeignKey(x => x.LastMissedAppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUpEvent>().HasOne(x => x.CareFollowUp).WithMany(x => x.Events).HasForeignKey(x => x.CareFollowUpId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUpEvent>().HasOne(x => x.Appointment).WithMany().HasForeignKey(x => x.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Appointment>().HasOne(x => x.Review).WithOne(r => r.Appointment)
            .HasForeignKey<Review>(r => r.AppointmentID);
        b.Entity<Payment>().HasOne(x => x.Appointment).WithMany(a => a.Payments).HasForeignKey(x => x.AppointmentID);
        b.Entity<Payment>().HasOne(x => x.PaymentMethod).WithMany().HasForeignKey(x => x.PaymentMethodID);
        b.Entity<Payment>().HasOne(x => x.PaymentStatus).WithMany().HasForeignKey(x => x.PaymentStatusID);
        b.Entity<PaymentRefund>().HasOne(x => x.Payment).WithMany(p => p.Refunds)
            .HasForeignKey(x => x.PaymentID).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Notification>().HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserID);
        b.Entity<Notification>().HasOne(x => x.RelatedAppointment).WithMany()
            .HasForeignKey(x => x.RelatedAppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AppointmentStatusHistory>().HasOne(x => x.Appointment).WithMany()
            .HasForeignKey(x => x.AppointmentID);
        b.Entity<AppointmentStatusHistory>().HasOne(x => x.BookingStatus).WithMany()
            .HasForeignKey(x => x.BookingStatusID);
        b.Entity<AppointmentStatusHistory>().HasOne(x => x.ChangedByUser).WithMany()
            .HasForeignKey(x => x.ChangedByUserID).OnDelete(DeleteBehavior.Restrict);

        // Money precision
        b.Entity<DoctorClinic>().Property(x => x.ConsultationPrice).HasPrecision(10, 2);
        b.Entity<Appointment>().Property(x => x.ConsultationPrice).HasPrecision(10, 2);
        b.Entity<Payment>().Property(x => x.Amount).HasPrecision(10, 2);
        b.Entity<Payment>().Property(x => x.RefundedAmount).HasPrecision(10, 2);

        // Check constraints mirroring V2.1 (provider-safe SQL subset)
        b.Entity<Patient>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_Patients_1",
                Database.IsSqlServer()
                    ? "[OwnerUserID] IS NOT NULL OR NULLIF(LTRIM(RTRIM([Phone])), N'') IS NOT NULL"
                    : "\"OwnerUserID\" IS NOT NULL OR length(trim(coalesce(\"Phone\",''))) > 0");
            t.HasCheckConstraint("CK_Patients_2",
                "[RelationshipType] IS NULL OR [RelationshipType] IN ('Self','Son','Daughter','Father','Mother','Spouse','Other')");
        });
        b.Entity<DoctorClinic>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_DoctorClinics_1", "[ConsultationPrice] >= 0");
            t.HasCheckConstraint("CK_DoctorClinics_2", "[ConsultationDurationMinutes] > 0");
        });
        b.Entity<Review>().ToTable(t =>
            t.HasCheckConstraint("CK_Reviews_1", "[Rating] BETWEEN 1 AND 5"));
        b.Entity<Appointment>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_Appointments_1", "[ConsultationPrice] >= 0");
            t.HasCheckConstraint("CK_Appointments_3", "[DurationMinutes] > 0 AND [DurationMinutes] <= 720");
        });
    }
}
