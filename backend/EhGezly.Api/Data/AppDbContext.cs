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
    public DbSet<DoctorInvite> DoctorInvites => Set<DoctorInvite>();
    public DbSet<Patient> Patients => Set<Patient>();
    public DbSet<Receptionist> Receptionists => Set<Receptionist>();
    public DbSet<Clinic> Clinics => Set<Clinic>();
    public DbSet<ClinicPhoto> ClinicPhotos => Set<ClinicPhoto>();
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
    public DbSet<PasswordResetLink> PasswordResetLinks => Set<PasswordResetLink>();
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
    public DbSet<NoShowStrike> NoShowStrikes => Set<NoShowStrike>();

    // Append-only protection at the application layer (DB triggers in migrations are the
    // second layer): audit/history/financial-terms rows may be inserted, never updated or
    // deleted through the DbContext. ExecuteUpdate/ExecuteDelete/raw SQL bypass this guard,
    // which is why the migration adds BEFORE UPDATE/DELETE triggers for the same tables.
    private void GuardAppendOnly()
    {
        static void Block<T>(IEnumerable<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<T>> entries, string what)
            where T : class
        {
            if (entries.Any(e => e.State is EntityState.Modified or EntityState.Deleted))
                throw new InvalidOperationException(what + " are append-only and cannot be modified or deleted.");
        }
        Block(ChangeTracker.Entries<AuditLog>(), "Audit logs");
        Block(ChangeTracker.Entries<CareCaseHistory>(), "Care case history rows");
        Block(ChangeTracker.Entries<CareFollowUpEvent>(), "Care follow-up events");
        Block(ChangeTracker.Entries<ClinicalNoteAddendum>(), "Clinical note addenda");
        Block(ChangeTracker.Entries<AppointmentFinancialTerms>(), "Booking financial terms");
        // No-show strikes are append-only except the one-time revocation triple.
        foreach (var entry in ChangeTracker.Entries<NoShowStrike>())
        {
            if (entry.State == EntityState.Deleted)
                throw new InvalidOperationException("No-show strikes are append-only and cannot be deleted.");
            if (entry.State == EntityState.Modified &&
                entry.Properties.Any(pr => pr.IsModified && pr.Metadata.Name is not
                    (nameof(NoShowStrike.RevokedAtUtc) or nameof(NoShowStrike.RevokedByUserID)
                     or nameof(NoShowStrike.RevokeReason))))
                throw new InvalidOperationException(
                    "No-show strikes are append-only; only the revocation fields may change.");
        }
        // Finalized notes: ANY property change (including CareCaseId/Version) is rejected,
        // matching the DB trigger exactly. Draft -> Finalized in one save is allowed.
        if (ChangeTracker.Entries<ClinicalNote>().Any(e => e.State == EntityState.Deleted ||
            e.State == EntityState.Modified &&
            string.Equals((string?)e.Property(nameof(ClinicalNote.Status)).OriginalValue,
                ClinicalNoteStates.Finalized, StringComparison.Ordinal)))
            throw new InvalidOperationException("Finalized clinical notes are immutable.");
        foreach (var entry in ChangeTracker.Entries<ClinicPaymentPolicy>())
            if (entry.State == EntityState.Deleted || (entry.State == EntityState.Modified &&
                entry.Properties.Any(pr => pr.IsModified && pr.Metadata.Name != nameof(ClinicPaymentPolicy.IsActive))))
                throw new InvalidOperationException("Payment policies are versioned, not edited.");
    }

    /// <summary>Canonical email key: trimmed, lower-cased (invariant).</summary>
    public static string NormalizeEmail(string? email) => (email ?? "").Trim().ToLowerInvariant();

    /// <summary>Canonical phone key: digits with Egyptian local 01xxxxxxxxx -> +201xxxxxxxxx;
    /// an explicit leading + is preserved. Mirrors the registration contract.</summary>
    public static string NormalizePhone(string? phone)
    {
        // Must agree exactly with Services.IdentityNormalize.Phone (registration contract).
        var raw = (phone ?? "").Trim();
        var cleaned = new string(raw.Where(c => char.IsDigit(c) || c == '+').ToArray());
        if (cleaned.StartsWith("00")) return "+" + cleaned[2..];
        if (cleaned.StartsWith("01") && cleaned.Length == 11) return "+20" + cleaned[1..];
        if (cleaned.StartsWith('0')) return "+20" + cleaned[1..];
        if (!cleaned.StartsWith('+') && cleaned.Length == 10 && cleaned.StartsWith('1'))
            return "+20" + cleaned;
        return cleaned.StartsWith('+') ? cleaned : "+" + cleaned;
    }

    /// <summary>True for a migration-assigned duplicate-identity key ("...#dup&lt;userId&gt;").
    /// Such accounts lost the normalized-key race to an earlier account and await a manual
    /// merge; recomputing their key from the raw Email/Phone on any later update would
    /// collide with the surviving account and make the duplicate row uneditable.</summary>
    private static bool HasDupSuffix(string? normalizedKey)
    {
        if (string.IsNullOrEmpty(normalizedKey)) return false;
        var marker = normalizedKey.LastIndexOf("#dup", StringComparison.Ordinal);
        if (marker < 0 || marker + 4 >= normalizedKey.Length) return false;
        for (var i = marker + 4; i < normalizedKey.Length; i++)
            if (!char.IsDigit(normalizedKey[i])) return false;
        return true;
    }

    private void PrepareSave()
    {
        GuardAppendOnly();
        foreach (var entry in ChangeTracker.Entries<User>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;
            // Preserve '#dup<id>' keys verbatim (see HasDupSuffix): only a manual merge
            // that clears the suffix re-enables recomputation for that key.
            if (!HasDupSuffix(entry.Entity.NormalizedEmail))
                entry.Entity.NormalizedEmail = NormalizeEmail(entry.Entity.Email);
            if (!HasDupSuffix(entry.Entity.NormalizedPhone))
                entry.Entity.NormalizedPhone = NormalizePhone(entry.Entity.Phone);
            if (string.IsNullOrWhiteSpace(entry.Entity.SecurityStamp))
                entry.Entity.SecurityStamp = Guid.NewGuid().ToString("N");
        }
        // All DateTime columns are UTC instants: convert Local, treat Unspecified as UTC so
        // SQLite TEXT storage/comparison stays chronological (legacy column names kept).
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;
            foreach (var prop in entry.Properties)
            {
                if (prop.Metadata.ClrType == typeof(DateTime) && prop.CurrentValue is DateTime dt)
                    prop.CurrentValue = dt.Kind switch
                    {
                        DateTimeKind.Local => dt.ToUniversalTime(),
                        DateTimeKind.Unspecified => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
                        _ => dt
                    };
                else if (prop.Metadata.ClrType == typeof(DateTime?) && prop.CurrentValue is DateTime ndt)
                    prop.CurrentValue = ndt.Kind switch
                    {
                        DateTimeKind.Local => ndt.ToUniversalTime(),
                        DateTimeKind.Unspecified => DateTime.SpecifyKind(ndt, DateTimeKind.Utc),
                        _ => ndt
                    };
            }
            // Optimistic-concurrency Version: increment centrally on update unless the caller
            // already bumped it explicitly (queue/case services do Version++ themselves).
            var version = entry.Properties.FirstOrDefault(pr => pr.Metadata.Name == "Version"
                && pr.Metadata.ClrType == typeof(long) && pr.Metadata.IsConcurrencyToken);
            if (entry.State == EntityState.Modified && version is not null && !version.IsModified
                && entry.Properties.Any(pr => pr.IsModified && pr != version))
                version.CurrentValue = (long)(version.OriginalValue ?? 0L) + 1;
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        PrepareSave();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        PrepareSave();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        // Keys (V2.1 naming)
        b.Entity<Gender>().HasKey(x => x.GenderID);
        b.Entity<Gender>().Property(x => x.GenderID).ValueGeneratedNever();
        b.Entity<Role>().HasKey(x => x.RoleID);
        b.Entity<Role>().Property(x => x.RoleID).ValueGeneratedNever();
        b.Entity<Specialization>().HasKey(x => x.SpecializationID);
        b.Entity<BookingStatus>().HasKey(x => x.BookingStatusID);
        b.Entity<BookingStatus>().Property(x => x.BookingStatusID).ValueGeneratedNever();
        b.Entity<PaymentMethod>().HasKey(x => x.PaymentMethodID);
        b.Entity<PaymentMethod>().Property(x => x.PaymentMethodID).ValueGeneratedNever();
        b.Entity<PaymentStatus>().HasKey(x => x.PaymentStatusID);
        b.Entity<PaymentStatus>().Property(x => x.PaymentStatusID).ValueGeneratedNever();
        b.Entity<User>().HasKey(x => x.UserID);
        b.Entity<Doctor>().HasKey(x => x.DoctorID);
        b.Entity<Patient>().HasKey(x => x.PatientID);
        b.Entity<Receptionist>().HasKey(x => x.ReceptionistID);
        b.Entity<Clinic>().HasKey(x => x.ClinicID);
        b.Entity<DoctorSchedule>().HasKey(x => x.ScheduleID);
        b.Entity<DoctorScheduleException>().HasKey(x => x.ExceptionID);
        b.Entity<DoctorSession>().HasKey(x => x.SessionID);
        b.Entity<DoctorSession>().HasOne(x => x.SourceException).WithMany()
            .HasForeignKey(x => x.SourceExceptionID).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Appointment>().HasKey(x => x.AppointmentID);
        b.Entity<SessionQueue>().HasKey(x => x.Id);
        b.Entity<QueueEntry>().HasKey(x => x.Id);
        b.Entity<Payment>().HasKey(x => x.PaymentID);
        b.Entity<Notification>().HasKey(x => x.NotificationID);
        b.Entity<PasswordResetLink>().HasKey(x => x.PasswordResetLinkID);
        b.Entity<PasswordResetLink>().Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
        b.Entity<PasswordResetLink>().HasIndex(x => x.TokenHash).IsUnique();
        b.Entity<PasswordResetLink>().HasIndex(x => new { x.UserID, x.ExpiresAtUtc });

        b.Entity<NotificationPreference>().HasKey(x => x.UserID);
        b.Entity<NotificationPreference>().Property(x => x.PreferredLanguage).HasMaxLength(5).IsRequired();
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
        b.Entity<NoShowStrike>().HasKey(x => x.Id);
        b.Entity<NoShowStrike>().Property(x => x.Kind).HasMaxLength(32).IsRequired();
        b.Entity<NoShowStrike>().Property(x => x.RevokeReason).HasMaxLength(300);
        // One strike per appointment ever: the central anti-double-count guard.
        b.Entity<NoShowStrike>().HasIndex(x => x.AppointmentID).IsUnique();
        b.Entity<NoShowStrike>().HasIndex(x => new { x.UserID, x.ExpiresAtUtc });
        b.Entity<NoShowStrike>().HasIndex(x => x.PatientID);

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
        b.Entity<User>().Property(x => x.SecurityStamp).HasMaxLength(64).IsRequired();
        b.Entity<User>().Property(x => x.NormalizedEmail).HasMaxLength(254).IsRequired();
        b.Entity<User>().Property(x => x.NormalizedPhone).HasMaxLength(32).IsRequired();
        b.Entity<User>().Property(x => x.Email).HasMaxLength(254).IsRequired();
        b.Entity<User>().Property(x => x.Phone).HasMaxLength(32).IsRequired();
        // Uniqueness is on the normalized keys (maintained centrally in PrepareSave), so
        // case/format variants cannot create duplicate accounts. Raw Email/Phone keep only
        // non-unique lookup indexes.
        b.Entity<User>().HasIndex(x => x.NormalizedEmail).IsUnique();
        b.Entity<User>().HasIndex(x => x.NormalizedPhone).IsUnique();
        b.Entity<User>().HasIndex(x => x.Email);
        b.Entity<User>().HasIndex(x => x.Phone);
        b.Entity<Doctor>().HasIndex(x => x.UserID).IsUnique();
        // Existing/admin-created doctors are approved; only public applicants pend.
        b.Entity<Doctor>().Property(x => x.ApprovalStatus)
            .HasDefaultValue(DoctorApprovalStatuses.Approved);
        b.Entity<Doctor>().HasIndex(x => x.ApprovalStatus);
        b.Entity<DoctorInvite>().HasKey(x => x.DoctorInviteID);
        b.Entity<DoctorInvite>().Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
        b.Entity<DoctorInvite>().HasIndex(x => x.TokenHash).IsUnique();
        b.Entity<DoctorInvite>().HasIndex(x => x.ExpiresAtUtc);
        b.Entity<Receptionist>().HasIndex(x => x.UserID).IsUnique();
        b.Entity<Review>().HasIndex(x => x.AppointmentID).IsUnique();
        b.Entity<PaymentRefund>().HasIndex(x => x.IdempotencyKey).IsUnique()
            .HasFilter("\"IdempotencyKey\" IS NOT NULL");
        b.Entity<PaymentRefund>().Property(x => x.Amount).HasPrecision(10, 2);

        // One Self patient profile per owner (filtered unique, as in V2.1)
        b.Entity<Patient>().HasIndex(x => x.OwnerUserID).IsUnique()
            .HasFilter("\"RelationshipType\" = 'Self' AND \"OwnerUserID\" IS NOT NULL");

        // Anti-double-booking: same doctor + date + start time while occupying
        b.Entity<Appointment>().HasIndex(x => new { x.DoctorID, x.AppointmentDate, x.AppointmentTime })
            .IsUnique()
            .HasFilter("\"BookingStatusID\" IN (1, 2, 3, 4)");

        b.Entity<DoctorSession>().HasIndex(x => new { x.DoctorID, x.ClinicID, x.SessionDate, x.StartTime }).IsUnique();
        b.Entity<DoctorSchedule>().HasIndex(x => new { x.DoctorID, x.ClinicID, x.DayOfWeek, x.StartTime })
            .IsUnique().HasFilter("\"IsActive\" = 1");
        b.Entity<DoctorScheduleException>().HasIndex(x => new { x.DoctorID, x.ClinicID, x.ExceptionDate, x.StartTime })
            .IsUnique().HasFilter("\"StartTime\" IS NOT NULL");
        b.Entity<DoctorScheduleException>().HasIndex(x => new { x.DoctorID, x.ClinicID, x.ExceptionDate })
            .IsUnique().HasFilter("\"StartTime\" IS NULL AND \"IsAvailable\" = 0");
        b.Entity<Appointment>().HasIndex(x => new { x.SessionID, x.QueueNumber }).IsUnique()
            .HasFilter("\"QueueNumber\" IS NOT NULL");
        b.Entity<Appointment>().HasIndex(x => new { x.BookedByUserID, x.IdempotencyKey }).IsUnique()
            .HasFilter("\"IdempotencyKey\" IS NOT NULL");
        b.Entity<Appointment>().Property(x => x.IdempotencyKey).HasMaxLength(100);
        b.Entity<Appointment>().HasIndex(x => new { x.PatientID, x.AppointmentDate });
        b.Entity<Appointment>().HasIndex(x => new { x.ClinicID, x.AppointmentDate });
        b.Entity<Appointment>().HasIndex(x => x.HoldExpiresAt);
        // No-show protection sweeps: unconfirmed rows by confirmation deadline.
        b.Entity<Appointment>().HasIndex(x => new { x.BookingStatusID, x.AttendanceConfirmationDeadlineUtc });
        b.Entity<Appointment>().HasIndex(x => x.RescheduledFromAppointmentID).IsUnique()
            .HasFilter("\"RescheduledFromAppointmentID\" IS NOT NULL");
        b.Entity<Notification>().HasIndex(x => new { x.UserID, x.IsRead, x.CreatedAt });
        b.Entity<Notification>().Property(x => x.EventKey).HasMaxLength(200);
        // Exactly-once event notifications (session shrink/close): filtered so
        // ordinary notices (EventKey null) and unlinked events never collide.
        b.Entity<Notification>().HasIndex(x => new { x.UserID, x.RelatedAppointmentID, x.EventKey })
            .IsUnique()
            .HasFilter("\"EventKey\" IS NOT NULL AND \"RelatedAppointmentID\" IS NOT NULL");
        b.Entity<Payment>().HasIndex(x => x.TransactionReference).IsUnique()
            .HasFilter("\"TransactionReference\" IS NOT NULL");
        b.Entity<SessionQueue>().HasIndex(x => x.DoctorSessionId).IsUnique();
        b.Entity<SessionQueue>().Property(x => x.Version).IsConcurrencyToken();
        b.Entity<QueueEntry>().Property(x => x.Version).IsConcurrencyToken();
        b.Entity<Appointment>().Property(x => x.Version).HasDefaultValue(1L).IsConcurrencyToken();
        b.Entity<Payment>().Property(x => x.Version).HasDefaultValue(1L).IsConcurrencyToken();
        b.Entity<CareFollowUp>().Property(x => x.Version).HasDefaultValue(1L).IsConcurrencyToken();
        b.Entity<SessionQueue>().Property(x => x.Status).HasMaxLength(20).IsRequired();
        b.Entity<SessionQueue>().Property(x => x.DisplayRoomLabel).HasMaxLength(40);
        b.Entity<QueueEntry>().Property(x => x.Status).HasMaxLength(24).IsRequired();
        b.Entity<QueueEntry>().HasIndex(x => new { x.SessionQueueId, x.TicketNumber }).IsUnique();
        b.Entity<QueueEntry>().HasIndex(x => x.AppointmentId).IsUnique();
        b.Entity<QueueEntry>().HasIndex(x => new { x.SessionQueueId, x.Status, x.TicketNumber });
        b.Entity<QueueEntry>().HasIndex(x => new { x.DoctorId, x.Status }).IsUnique()
            .HasFilter("\"Status\" IN ('Called', 'InConsultation')");

        // Round 6E: session-scoped waiting-room display devices. Only hashes of pairing codes
        // and opaque display tokens are stored; raw credentials never reach the database.
        b.Entity<QueueDisplayDevice>().HasKey(x => x.Id);
        b.Entity<QueueDisplayDevice>().Property(x => x.Label).HasMaxLength(60);
        b.Entity<QueueDisplayDevice>().Property(x => x.PairingCodeHash).HasMaxLength(64).IsRequired();
        b.Entity<QueueDisplayDevice>().Property(x => x.TokenHash).HasMaxLength(64);
        b.Entity<QueueDisplayDevice>().HasIndex(x => x.PairingCodeHash).IsUnique();
        b.Entity<QueueDisplayDevice>().HasIndex(x => x.TokenHash).IsUnique()
            .HasFilter("\"TokenHash\" IS NOT NULL");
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
            .HasFilter("\"PaymentStatusID\" IN (2, 6)");
        PaymentModelConfiguration.Configure(b);

        // Relationships
        b.Entity<UserRole>().HasOne(x => x.User).WithMany(u => u.UserRoles).HasForeignKey(x => x.UserID).OnDelete(DeleteBehavior.Cascade);
        b.Entity<UserRole>().HasOne(x => x.Role).WithMany().HasForeignKey(x => x.RoleID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<User>().HasOne(x => x.Gender).WithMany().HasForeignKey(x => x.GenderID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<Doctor>().HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Doctor>().HasOne(x => x.Specialization).WithMany().HasForeignKey(x => x.SpecializationID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Patient>().HasOne(x => x.OwnerUser).WithMany().HasForeignKey(x => x.OwnerUserID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<Patient>().HasOne(x => x.Gender).WithMany().HasForeignKey(x => x.GenderID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<Receptionist>().HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicPhoto>().HasKey(x => x.ClinicPhotoID);
        // Photos are meaningless without their clinic; clinics are deactivated,
        // never hard-deleted in the product, so cascade only fires on a manual
        // DB delete of the clinic row itself.
        b.Entity<ClinicPhoto>().HasOne(x => x.Clinic).WithMany(c => c.Photos)
            .HasForeignKey(x => x.ClinicID).OnDelete(DeleteBehavior.Cascade);
        b.Entity<ClinicPhoto>().HasIndex(x => new { x.ClinicID, x.SortOrder });
        b.Entity<Clinic>().HasOne(x => x.CreatedByDoctor).WithMany()
            .HasForeignKey(x => x.CreatedByDoctorID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Clinic>().HasIndex(x => x.CreatedByDoctorID);
        b.Entity<DoctorClinic>().HasOne(x => x.Doctor).WithMany(d => d.DoctorClinics).HasForeignKey(x => x.DoctorID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DoctorClinic>().HasOne(x => x.Clinic).WithMany().HasForeignKey(x => x.ClinicID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicReceptionist>().HasOne(x => x.Clinic).WithMany().HasForeignKey(x => x.ClinicID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicReceptionist>().HasOne(x => x.Receptionist)
            .WithMany(r => r.ClinicReceptionists).HasForeignKey(x => x.ReceptionistID).OnDelete(DeleteBehavior.Restrict);

        // Composite FKs to DoctorClinics (DoctorID, ClinicID) — as in V2.1
        b.Entity<DoctorSchedule>().HasOne(x => x.DoctorClinic).WithMany()
            .HasForeignKey(x => new { x.DoctorID, x.ClinicID }).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DoctorScheduleException>().HasOne(x => x.DoctorClinic).WithMany()
            .HasForeignKey(x => new { x.DoctorID, x.ClinicID }).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DoctorSession>().HasOne(x => x.DoctorClinic).WithMany()
            .HasForeignKey(x => new { x.DoctorID, x.ClinicID }).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DoctorSession>().HasOne(x => x.Schedule).WithMany()
            .HasForeignKey(x => x.ScheduleID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Appointment>().HasOne(x => x.DoctorClinic).WithMany()
            .HasForeignKey(x => new { x.DoctorID, x.ClinicID }).OnDelete(DeleteBehavior.Restrict);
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
        b.Entity<Appointment>().HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Appointment>().HasOne(x => x.BookedByUser).WithMany().HasForeignKey(x => x.BookedByUserID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<Appointment>().HasOne(x => x.BookingStatus).WithMany().HasForeignKey(x => x.BookingStatusID).OnDelete(DeleteBehavior.Restrict);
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
        b.Entity<ClinicalNote>().HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne(x => x.Clinic).WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne(x => x.Doctor).WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne(x => x.Appointment).WithMany().HasForeignKey(x => x.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne(x => x.CareCase).WithMany().HasForeignKey(x => x.CareCaseId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNoteAddendum>().HasOne(x => x.ClinicalNote).WithMany(x => x.Addenda).HasForeignKey(x => x.ClinicalNoteId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.CareCase).WithMany().HasForeignKey(x => x.CareCaseId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.Clinic).WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.Doctor).WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.SourceAppointment).WithMany().HasForeignKey(x => x.SourceAppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.BookedAppointment).WithMany().HasForeignKey(x => x.BookedAppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne(x => x.LastMissedAppointment).WithMany().HasForeignKey(x => x.LastMissedAppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUpEvent>().HasOne(x => x.CareFollowUp).WithMany(x => x.Events).HasForeignKey(x => x.CareFollowUpId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUpEvent>().HasOne(x => x.Appointment).WithMany().HasForeignKey(x => x.AppointmentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<NoShowStrike>().HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<NoShowStrike>().HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<NoShowStrike>().HasOne(x => x.Appointment).WithMany().HasForeignKey(x => x.AppointmentID)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<Appointment>().HasOne(x => x.Review).WithOne(r => r.Appointment)
            .HasForeignKey<Review>(r => r.AppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Payment>().HasOne(x => x.Appointment).WithMany(a => a.Payments).HasForeignKey(x => x.AppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Payment>().HasOne(x => x.PaymentMethod).WithMany().HasForeignKey(x => x.PaymentMethodID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Payment>().HasOne(x => x.PaymentStatus).WithMany().HasForeignKey(x => x.PaymentStatusID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PaymentRefund>().HasOne(x => x.Payment).WithMany(p => p.Refunds)
            .HasForeignKey(x => x.PaymentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Notification>().HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserID).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Notification>().HasOne(x => x.RelatedAppointment).WithMany()
            .HasForeignKey(x => x.RelatedAppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AppointmentStatusHistory>().HasOne(x => x.Appointment).WithMany()
            .HasForeignKey(x => x.AppointmentID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AppointmentStatusHistory>().HasOne(x => x.BookingStatus).WithMany()
            .HasForeignKey(x => x.BookingStatusID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AppointmentStatusHistory>().HasOne(x => x.ChangedByUser).WithMany()
            .HasForeignKey(x => x.ChangedByUserID).OnDelete(DeleteBehavior.Restrict);

        // Bounded text (SQLite ignores maxLength, but the model documents/enforces intent
        // for validation and any future provider; check constraints below are the DB guard).
        b.Entity<User>().Property(x => x.FullName).HasMaxLength(200).IsRequired();
        b.Entity<User>().Property(x => x.PasswordHash).HasMaxLength(512).IsRequired();
        b.Entity<Clinic>().Property(x => x.Name).HasMaxLength(200).IsRequired();
        b.Entity<ClinicPhoto>().Property(x => x.Url).HasMaxLength(1000).IsRequired();
        b.Entity<ClinicPhoto>().Property(x => x.SourceName).HasMaxLength(200).IsRequired();
        b.Entity<ClinicPhoto>().Property(x => x.Attribution).HasMaxLength(500).IsRequired();
        b.Entity<ClinicPhoto>().Property(x => x.CaptionAr).HasMaxLength(300);
        b.Entity<ClinicPhoto>().Property(x => x.CaptionEn).HasMaxLength(300);
        b.Entity<ClinicPhoto>().Property(x => x.Kind).HasMaxLength(20).IsRequired();
        b.Entity<Payment>().Property(x => x.Purpose).HasMaxLength(40).IsRequired();
        b.Entity<Payment>().Property(x => x.TransactionReference).HasMaxLength(200);
        b.Entity<PaymentRefund>().Property(x => x.IdempotencyKey).HasMaxLength(200);
        b.Entity<Notification>().Property(x => x.Title).HasMaxLength(200).IsRequired();
        b.Entity<Notification>().Property(x => x.Body).HasMaxLength(4000).IsRequired();
        b.Entity<ContactMessage>().Property(x => x.Message).HasMaxLength(4000).IsRequired();
        b.Entity<Appointment>().Property(x => x.VisitReason).HasMaxLength(1000);
        b.Entity<Appointment>().Property(x => x.Notes).HasMaxLength(2000);

        b.Entity<QueueEntry>().HasOne(x => x.Doctor).WithMany().HasForeignKey(x => x.DoctorId)
            .OnDelete(DeleteBehavior.Restrict);
        b.Entity<NotificationPreference>().HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserID)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<PasswordResetLink>().HasOne(x => x.User).WithMany()
            .HasForeignKey(x => x.UserID).OnDelete(DeleteBehavior.Cascade);
        // FK/ownership strengthening (2026-12-24 merge): actor/owner id columns
        // that were bare ints now reference their tables. SetNull where the
        // reference is historical metadata (deleting the clinic/user must not
        // cascade-delete the doctor/invite/reset history); Restrict where the
        // row is meaningless without its actor. No cascade deletes added.
        b.Entity<Doctor>().HasOne<Clinic>().WithMany()
            .HasForeignKey(x => x.RequestedClinicID).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Doctor>().HasIndex(x => x.RequestedClinicID);
        b.Entity<Doctor>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.ReviewedByUserID).OnDelete(DeleteBehavior.SetNull);
        b.Entity<DoctorInvite>().HasOne<Doctor>().WithMany()
            .HasForeignKey(x => x.UsedByDoctorID).OnDelete(DeleteBehavior.SetNull);
        b.Entity<DoctorInvite>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.CreatedByUserID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasswordResetLink>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.CreatedByUserID).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Appointment>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.AttendanceConfirmedByUserID).OnDelete(DeleteBehavior.SetNull);
        b.Entity<NoShowStrike>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.RevokedByUserID).OnDelete(DeleteBehavior.SetNull);
        b.Entity<PaymentRefund>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.CreatedByUserID).OnDelete(DeleteBehavior.SetNull);
        // Clinical/queue actor columns (same merge): Restrict — clinical
        // history must never lose its author silently; users are deactivated,
        // not deleted, in this product.
        b.Entity<QueueDisplayDevice>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<CareCase>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseMilestone>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseMilestone>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.CompletedByUserId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<CareCaseEncounterLink>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.LinkedByUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareCaseNoteLink>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.LinkedByUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNote>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.AuthorUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClinicalNoteAddendum>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.AuthorUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CareFollowUp>().HasOne<User>().WithMany()
            .HasForeignKey(x => x.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        // Composite-FK note (M2): ClinicalNote/CareCase/CareFollowUp denormalized
        // Patient/Clinic/Doctor ids are FK-checked individually; exact match against the
        // source appointment is enforced by the service layer + append-only triggers, since
        // a composite FK would need a unique key on Appointments(ID,Patient,Clinic,Doctor)
        // and would block legitimate case re-assignment. Documented residual.

        // Money precision
        b.Entity<DoctorClinic>().Property(x => x.ConsultationPrice).HasPrecision(10, 2);
        b.Entity<Appointment>().Property(x => x.ConsultationPrice).HasPrecision(10, 2);
        b.Entity<Payment>().Property(x => x.Amount).HasPrecision(10, 2);
        b.Entity<Payment>().Property(x => x.RefundedAmount).HasPrecision(10, 2);

        // Check constraints mirroring V2.1 (provider-safe SQL subset)
        b.Entity<Patient>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_Patients_1",
                "\"OwnerUserID\" IS NOT NULL OR length(trim(coalesce(\"Phone\",''))) > 0");
            t.HasCheckConstraint("CK_Patients_2",
                "[RelationshipType] IS NULL OR [RelationshipType] IN ('Self','Son','Daughter','Father','Mother','Spouse','Brother','Sister','Other')");
        });
        b.Entity<DoctorClinic>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_DoctorClinics_1", "[ConsultationPrice] >= 0");
            t.HasCheckConstraint("CK_DoctorClinics_2", "[ConsultationDurationMinutes] > 0");
            t.HasCheckConstraint("CK_DoctorClinics_MaxPatientsPerDay",
                "\"MaxPatientsPerDay\" IS NULL OR \"MaxPatientsPerDay\" > 0");
        });
        b.Entity<Review>().ToTable(t =>
            t.HasCheckConstraint("CK_Reviews_1", "[Rating] BETWEEN 1 AND 5"));
        b.Entity<ClinicPhoto>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_ClinicPhotos_Kind",
                "\"Kind\" IN ('Facade','Entrance','Landmark','Street','Other')");
            t.HasCheckConstraint("CK_ClinicPhotos_SortOrder", "\"SortOrder\" >= 0");
        });
        // Map pin: both coordinates or neither, within WGS84 ranges.
        b.Entity<Clinic>().ToTable(t =>
            t.HasCheckConstraint("CK_Clinics_Coordinates",
                "(\"Latitude\" IS NULL AND \"Longitude\" IS NULL) OR " +
                "(\"Latitude\" BETWEEN -90 AND 90 AND \"Longitude\" BETWEEN -180 AND 180)"));
        b.Entity<Appointment>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_Appointments_1", "[ConsultationPrice] >= 0");
            t.HasCheckConstraint("CK_Appointments_3", "[DurationMinutes] > 0 AND [DurationMinutes] <= 720");
            t.HasCheckConstraint("CK_Appointments_QueueNumber", "\"QueueNumber\" IS NULL OR \"QueueNumber\" > 0");
            t.HasCheckConstraint("CK_Appointments_RescheduledFrom",
                "\"RescheduledFromAppointmentID\" IS NULL OR \"RescheduledFromAppointmentID\" <> \"AppointmentID\"");
            // No appointment may cross midnight (overlap trigger is same-day scoped, M3).
            t.HasCheckConstraint("CK_Appointments_NoMidnightCross",
                "CAST(substr(\"AppointmentTime\",1,2) AS INTEGER) * 60 + CAST(substr(\"AppointmentTime\",4,2) AS INTEGER) + \"DurationMinutes\" <= 1440");
            t.HasCheckConstraint("CK_Appointments_HoldAfterCreate",
                "\"HoldExpiresAt\" IS NULL OR \"HoldExpiresAt\" > \"CreatedAt\"");
        });
        // Money + purpose guards (H8). Decimal columns are TEXT in SQLite; CAST for compare.
        b.Entity<Payment>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_Payments_Amount",
                "CAST(\"Amount\" AS REAL) > 0 AND CAST(\"RefundedAmount\" AS REAL) >= 0 AND CAST(\"RefundedAmount\" AS REAL) <= CAST(\"Amount\" AS REAL)");
            t.HasCheckConstraint("CK_Payments_Purpose",
                "\"Purpose\" IN ('FullPayment','BookingDeposit','ClinicBalance')");
        });
        b.Entity<PaymentRefund>().ToTable(t =>
            t.HasCheckConstraint("CK_PaymentRefunds_Amount", "CAST(\"Amount\" AS REAL) > 0"));
        b.Entity<DoctorSchedule>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_DoctorSchedules_DayOfWeek", "\"DayOfWeek\" BETWEEN 0 AND 6");
            t.HasCheckConstraint("CK_DoctorSchedules_TimeRange", "\"EndTime\" > \"StartTime\"");
            t.HasCheckConstraint("CK_DoctorSchedules_SlotDuration", "\"SlotDurationMinutes\" > 0");
            t.HasCheckConstraint("CK_DoctorSchedules_MaxPatients", "\"MaxPatients\" IS NULL OR \"MaxPatients\" > 0");
        });
        b.Entity<DoctorScheduleException>().ToTable(t =>
            t.HasCheckConstraint("CK_DoctorScheduleExceptions_TimeRange",
                "(\"StartTime\" IS NULL AND \"EndTime\" IS NULL) OR (\"StartTime\" IS NOT NULL AND \"EndTime\" IS NOT NULL AND \"EndTime\" > \"StartTime\")"));
        b.Entity<DoctorSession>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_DoctorSessions_TimeRange", "\"EndTime\" > \"StartTime\"");
            t.HasCheckConstraint("CK_DoctorSessions_MaxPatients", "\"MaxPatients\" IS NULL OR \"MaxPatients\" > 0");
        });
        b.Entity<SessionQueue>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_SessionQueues_Status",
                "\"Status\" IN ('NotStarted','Open','Paused','Closed')");
            t.HasCheckConstraint("CK_SessionQueues_NextTicket", "\"NextTicketNumber\" > 0");
        });
        b.Entity<QueueEntry>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_QueueEntries_Status",
                "\"Status\" IN ('Waiting','Called','InConsultation','Completed','Skipped','NoShow','Cancelled')");
            t.HasCheckConstraint("CK_QueueEntries_Ticket", "\"TicketNumber\" > 0 AND \"RecallCount\" >= 0");
        });
        b.Entity<CareCase>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_CareCases_Status",
                "\"Status\" IN ('Open','Monitoring','NeedsFollowUp','Closed')");
            t.HasCheckConstraint("CK_CareCases_Priority",
                "\"Priority\" IN ('Routine','Watch','PriorityFollowUp')");
        });
        b.Entity<ClinicalNote>().ToTable(t =>
            t.HasCheckConstraint("CK_ClinicalNotes_Status", "\"Status\" IN ('Draft','Finalized')"));
        b.Entity<CareFollowUp>().ToTable(t =>
            t.HasCheckConstraint("CK_CareFollowUps_Status",
                "\"Status\" IN ('NeedsScheduling','NeedsRescheduling','MissedAppointment','Scheduled','Completed','Cancelled')"));
        b.Entity<CareCaseMilestone>().ToTable(t =>
            t.HasCheckConstraint("CK_CareCaseMilestones_Status",
                "\"Status\" IN ('Pending','Completed','Cancelled')"));
        b.Entity<User>().ToTable(t =>
            t.HasCheckConstraint("CK_Users_FailedLoginCount", "\"FailedLoginCount\" >= 0"));
        b.Entity<NoShowStrike>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_NoShowStrikes_Kind",
                "\"Kind\" IN ('LateCancel','AutoCancelUnconfirmed','NoShow','QueueNoShow','AutoNoShow')");
            t.HasCheckConstraint("CK_NoShowStrikes_Points", "\"Points\" > 0");
            t.HasCheckConstraint("CK_NoShowStrikes_Expiry", "\"ExpiresAtUtc\" > \"CreatedAtUtc\"");
        });
    }
}
