using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Round8FixAllHardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Appointments_BookingStatuses_BookingStatusID",
                table: "Appointments");

            migrationBuilder.DropForeignKey(
                name: "FK_Appointments_DoctorClinics_DoctorID_ClinicID",
                table: "Appointments");

            migrationBuilder.DropForeignKey(
                name: "FK_Appointments_Patients_PatientID",
                table: "Appointments");

            migrationBuilder.DropForeignKey(
                name: "FK_AppointmentStatusHistory_Appointments_AppointmentID",
                table: "AppointmentStatusHistory");

            migrationBuilder.DropForeignKey(
                name: "FK_AppointmentStatusHistory_BookingStatuses_BookingStatusID",
                table: "AppointmentStatusHistory");

            migrationBuilder.DropForeignKey(
                name: "FK_ClinicReceptionists_Clinics_ClinicID",
                table: "ClinicReceptionists");

            migrationBuilder.DropForeignKey(
                name: "FK_ClinicReceptionists_Receptionists_ReceptionistID",
                table: "ClinicReceptionists");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorClinics_Clinics_ClinicID",
                table: "DoctorClinics");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorClinics_Doctors_DoctorID",
                table: "DoctorClinics");

            migrationBuilder.DropForeignKey(
                name: "FK_Doctors_Specializations_SpecializationID",
                table: "Doctors");

            migrationBuilder.DropForeignKey(
                name: "FK_Doctors_Users_UserID",
                table: "Doctors");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorScheduleExceptions_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorScheduleExceptions");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorSchedules_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorSchedules");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorSessions_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorSessions");

            migrationBuilder.DropForeignKey(
                name: "FK_PaymentRefunds_Payments_PaymentID",
                table: "PaymentRefunds");

            migrationBuilder.DropForeignKey(
                name: "FK_Payments_Appointments_AppointmentID",
                table: "Payments");

            migrationBuilder.DropForeignKey(
                name: "FK_Payments_PaymentMethods_PaymentMethodID",
                table: "Payments");

            migrationBuilder.DropForeignKey(
                name: "FK_Payments_PaymentStatuses_PaymentStatusID",
                table: "Payments");

            migrationBuilder.DropForeignKey(
                name: "FK_Receptionists_Users_UserID",
                table: "Receptionists");

            migrationBuilder.DropForeignKey(
                name: "FK_Reviews_Appointments_AppointmentID",
                table: "Reviews");

            migrationBuilder.DropForeignKey(
                name: "FK_UserRoles_Roles_RoleID",
                table: "UserRoles");

            migrationBuilder.DropIndex(
                name: "IX_Users_Email",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_Users_Phone",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_PaymentRefundRequests_Provider_ProviderRefundReference",
                table: "PaymentRefundRequests");

            migrationBuilder.DropIndex(
                name: "IX_PaymentAttempts_Provider_ProviderOrderReference",
                table: "PaymentAttempts");

            migrationBuilder.DropIndex(
                name: "IX_PaymentAttempts_Provider_ProviderTransactionReference",
                table: "PaymentAttempts");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserID",
                table: "Notifications");

            migrationBuilder.DropIndex(
                name: "IX_NotificationPreferences_UserID",
                table: "NotificationPreferences");

            migrationBuilder.DropIndex(
                name: "IX_NotificationOutbox_DeduplicationKey",
                table: "NotificationOutbox");

            migrationBuilder.DropIndex(
                name: "IX_DoctorSessions_DoctorID_ClinicID",
                table: "DoctorSessions");

            migrationBuilder.DropIndex(
                name: "IX_DoctorSchedules_DoctorID_ClinicID",
                table: "DoctorSchedules");

            migrationBuilder.DropIndex(
                name: "IX_DoctorScheduleExceptions_DoctorID_ClinicID",
                table: "DoctorScheduleExceptions");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_BookedByUserID",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_PatientID",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_RescheduledFromAppointmentID",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_SessionID",
                table: "Appointments");

            migrationBuilder.AddColumn<DateTime>(
                name: "EmailVerificationIssuedAtUtc",
                table: "Users",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FailedLoginCount",
                table: "Users",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "LockoutEndUtc",
                table: "Users",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MustChangePassword",
                table: "Users",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "NormalizedEmail",
                table: "Users",
                type: "TEXT",
                maxLength: 254,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "NormalizedPhone",
                table: "Users",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "SecurityStamp",
                table: "Users",
                type: "TEXT",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AlterColumn<int>(
                name: "RoleID",
                table: "Roles",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .OldAnnotation("Sqlite:Autoincrement", true);

            migrationBuilder.AlterColumn<int>(
                name: "PaymentStatusID",
                table: "PaymentStatuses",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .OldAnnotation("Sqlite:Autoincrement", true);

            migrationBuilder.AddColumn<long>(
                name: "Version",
                table: "Payments",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.AddColumn<DateTime>(
                name: "GatewayRequestSentAtUtc",
                table: "PaymentRefundRequests",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "PaymentMethodID",
                table: "PaymentMethods",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .OldAnnotation("Sqlite:Autoincrement", true);

            migrationBuilder.AlterColumn<int>(
                name: "UserID",
                table: "NotificationPreferences",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .OldAnnotation("Sqlite:Autoincrement", true);

            migrationBuilder.AlterColumn<int>(
                name: "GenderID",
                table: "Genders",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .OldAnnotation("Sqlite:Autoincrement", true);

            migrationBuilder.AddColumn<bool>(
                name: "IsBookable",
                table: "DoctorSessions",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RecommendedDueAtUtc",
                table: "CareFollowUps",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "Version",
                table: "CareFollowUps",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.AlterColumn<int>(
                name: "BookingStatusID",
                table: "BookingStatuses",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .OldAnnotation("Sqlite:Autoincrement", true);

            migrationBuilder.AddColumn<string>(
                name: "IdempotencyKey",
                table: "Appointments",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "Version",
                table: "Appointments",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1L);


            // Round 8 coordinator raw SQL (hand-augmented): backfill + defensive dedupe/cleanup
            // BEFORE the unique indexes and check constraints below are created. A pre-migration
            // backup is taken by DatabaseMigrator before this runs. Duplicate normalized
            // identities keep the earliest account reachable; later duplicates get a '#dup<id>'
            // suffix on the normalized key only (raw Email/Phone untouched) and need a manual
            // account merge. Bogus Purpose/Status values are deliberately NOT rewritten: the
            // check constraints will fail loudly instead of silently inventing history.
            migrationBuilder.Sql("""
                UPDATE "Users" SET "NormalizedEmail" = CASE
                    WHEN trim(coalesce("Email", '')) = '' THEN 'invalid-' || "UserID" || '@invalid.local'
                    ELSE lower(trim("Email")) END;
                UPDATE "Users" SET "NormalizedPhone" = CASE
                    WHEN substr(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', ''), 1, 2) = '00' THEN '+' || substr(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', ''), 3)
                    WHEN substr(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', ''), 1, 2) = '01' AND length(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', '')) = 11 THEN '+20' || substr(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', ''), 2)
                    WHEN substr(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', ''), 1, 1) = '0' THEN '+20' || substr(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', ''), 2)
                    WHEN substr(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', ''), 1, 1) <> '+' AND length(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', '')) = 10 AND substr(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', ''), 1, 1) = '1' THEN '+20' || replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', '')
                    WHEN substr(replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', ''), 1, 1) = '+' THEN replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', '')
                    ELSE '+' || replace(replace(replace(replace(replace(coalesce("Phone", ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', '')
                END;
                UPDATE "Users" SET "SecurityStamp" =
                    substr(lower(hex(randomblob(16))), 1, 24) || printf('%08x', "UserID");
                UPDATE "Users" SET "NormalizedEmail" = "NormalizedEmail" || '#dup' || "UserID"
                    WHERE "UserID" NOT IN (SELECT MIN("UserID") FROM "Users" GROUP BY "NormalizedEmail");
                UPDATE "Users" SET "NormalizedPhone" = "NormalizedPhone" || '#dup' || "UserID"
                    WHERE "UserID" NOT IN (SELECT MIN("UserID") FROM "Users" GROUP BY "NormalizedPhone");

                -- Duplicate session slots: drop unreferenced copies; referenced copies are
                -- deactivated and shifted by seconds so history/FKs survive.
                DELETE FROM "DoctorSessions"
                    WHERE "SessionID" NOT IN (SELECT MIN("SessionID") FROM "DoctorSessions"
                        GROUP BY "DoctorID", "ClinicID", "SessionDate", "StartTime")
                      AND "SessionID" NOT IN (SELECT "SessionID" FROM "Appointments")
                      AND "SessionID" NOT IN (SELECT "DoctorSessionId" FROM "SessionQueues");
                UPDATE "DoctorSessions" SET
                        "StartTime" = time("StartTime", '+' || (("SessionID" % 50) + 1) || ' seconds'),
                        "IsBookable" = 0, "IsActive" = 0
                    WHERE "SessionID" NOT IN (SELECT MIN("SessionID") FROM "DoctorSessions"
                        GROUP BY "DoctorID", "ClinicID", "SessionDate", "StartTime");

                UPDATE "DoctorSchedules" SET "IsActive" = 0
                    WHERE "IsActive" = 1 AND "ScheduleID" NOT IN (
                        SELECT MIN("ScheduleID") FROM "DoctorSchedules" WHERE "IsActive" = 1
                        GROUP BY "DoctorID", "ClinicID", "DayOfWeek", "StartTime");
                DELETE FROM "DoctorScheduleExceptions"
                    WHERE "ExceptionID" NOT IN (SELECT MIN("ExceptionID") FROM "DoctorScheduleExceptions"
                        GROUP BY "DoctorID", "ClinicID", "ExceptionDate", "StartTime", "IsAvailable");

                UPDATE "NotificationOutbox" SET "DeduplicationKey" = "DeduplicationKey" || '#dup' || "Id"
                    WHERE "DeduplicationKey" IS NOT NULL AND "RecipientUserID" IS NOT NULL
                      AND "Id" NOT IN (SELECT MIN("Id") FROM "NotificationOutbox"
                        WHERE "DeduplicationKey" IS NOT NULL AND "RecipientUserID" IS NOT NULL
                        GROUP BY "RecipientUserID", "DeduplicationKey");
                UPDATE "Payments" SET "TransactionReference" = "TransactionReference" || '#dup' || "PaymentID"
                    WHERE "TransactionReference" IS NOT NULL
                      AND "PaymentID" NOT IN (SELECT MIN("PaymentID") FROM "Payments"
                        WHERE "TransactionReference" IS NOT NULL GROUP BY "TransactionReference");
                UPDATE "PaymentAttempts" SET "ProviderOrderReference" = "ProviderOrderReference" || '#dup' || "Id"
                    WHERE "ProviderOrderReference" IS NOT NULL
                      AND "Id" NOT IN (SELECT MIN("Id") FROM "PaymentAttempts"
                        WHERE "ProviderOrderReference" IS NOT NULL GROUP BY "Provider", "ProviderOrderReference");
                UPDATE "PaymentAttempts" SET "ProviderTransactionReference" = "ProviderTransactionReference" || '#dup' || "Id"
                    WHERE "ProviderTransactionReference" IS NOT NULL
                      AND "Id" NOT IN (SELECT MIN("Id") FROM "PaymentAttempts"
                        WHERE "ProviderTransactionReference" IS NOT NULL GROUP BY "Provider", "ProviderTransactionReference");
                UPDATE "PaymentRefundRequests" SET "ProviderRefundReference" = "ProviderRefundReference" || '#dup' || "Id"
                    WHERE "ProviderRefundReference" IS NOT NULL
                      AND "Id" NOT IN (SELECT MIN("Id") FROM "PaymentRefundRequests"
                        WHERE "ProviderRefundReference" IS NOT NULL GROUP BY "Provider", "ProviderRefundReference");

                UPDATE "Appointments" SET "QueueNumber" = NULL
                    WHERE "QueueNumber" IS NOT NULL
                      AND "AppointmentID" NOT IN (SELECT MIN("AppointmentID") FROM "Appointments"
                        WHERE "QueueNumber" IS NOT NULL GROUP BY "SessionID", "QueueNumber");
                UPDATE "Appointments" SET "RescheduledFromAppointmentID" = NULL
                    WHERE "RescheduledFromAppointmentID" IS NOT NULL
                      AND ("RescheduledFromAppointmentID" = "AppointmentID"
                        OR "AppointmentID" NOT IN (SELECT MIN("AppointmentID") FROM "Appointments"
                            WHERE "RescheduledFromAppointmentID" IS NOT NULL
                            GROUP BY "RescheduledFromAppointmentID"));

                -- Orphans for the new FKs.
                DELETE FROM "NotificationPreferences"
                    WHERE "UserID" NOT IN (SELECT "UserID" FROM "Users");
                UPDATE "NotificationOutbox" SET "RecipientUserID" = NULL
                    WHERE "RecipientUserID" IS NOT NULL
                      AND "RecipientUserID" NOT IN (SELECT "UserID" FROM "Users");
                UPDATE "QueueEntries" SET "DoctorId" = (
                        SELECT "DoctorID" FROM "Appointments"
                        WHERE "Appointments"."AppointmentID" = "QueueEntries"."AppointmentId")
                    WHERE "DoctorId" NOT IN (SELECT "DoctorID" FROM "Doctors")
                      AND "AppointmentId" IN (SELECT "AppointmentID" FROM "Appointments"
                        WHERE "DoctorID" IN (SELECT "DoctorID" FROM "Doctors"));
                DELETE FROM "QueueEntries"
                    WHERE "DoctorId" NOT IN (SELECT "DoctorID" FROM "Doctors");

                -- Mechanical check-constraint repairs (no money/history invention).
                UPDATE "Payments" SET "RefundedAmount" = CASE
                        WHEN CAST("RefundedAmount" AS REAL) < 0 THEN '0'
                        WHEN CAST("RefundedAmount" AS REAL) > CAST("Amount" AS REAL) THEN "Amount"
                        ELSE "RefundedAmount" END
                    WHERE CAST("Amount" AS REAL) > 0;
                UPDATE "DoctorSessions" SET "MaxPatients" = NULL WHERE "MaxPatients" IS NOT NULL AND "MaxPatients" <= 0;
                UPDATE "DoctorSessions" SET "EndTime" = time("StartTime", '+30 minutes'), "IsBookable" = 0
                    WHERE "EndTime" <= "StartTime";
                DELETE FROM "DoctorSchedules" WHERE "DayOfWeek" NOT BETWEEN 0 AND 6;
                UPDATE "DoctorSchedules" SET "MaxPatients" = NULL WHERE "MaxPatients" IS NOT NULL AND "MaxPatients" <= 0;
                UPDATE "DoctorSchedules" SET "SlotDurationMinutes" = 30 WHERE "SlotDurationMinutes" <= 0;
                UPDATE "DoctorSchedules" SET "EndTime" = time("StartTime", '+30 minutes'), "IsActive" = 0
                    WHERE "EndTime" <= "StartTime";
                UPDATE "DoctorScheduleExceptions" SET "EndTime" = time("StartTime", '+30 minutes')
                    WHERE "StartTime" IS NOT NULL AND "EndTime" IS NOT NULL AND "EndTime" <= "StartTime";
                UPDATE "DoctorClinics" SET "MaxPatientsPerDay" = NULL
                    WHERE "MaxPatientsPerDay" IS NOT NULL AND "MaxPatientsPerDay" <= 0;
                UPDATE "Appointments" SET "QueueNumber" = NULL WHERE "QueueNumber" IS NOT NULL AND "QueueNumber" <= 0;
                UPDATE "Appointments" SET "HoldExpiresAt" = NULL
                    WHERE "HoldExpiresAt" IS NOT NULL AND "HoldExpiresAt" <= "CreatedAt";
                UPDATE "Appointments" SET "DurationMinutes" = MAX(1,
                        1440 - (CAST(substr("AppointmentTime", 1, 2) AS INTEGER) * 60
                              + CAST(substr("AppointmentTime", 4, 2) AS INTEGER)))
                    WHERE CAST(substr("AppointmentTime", 1, 2) AS INTEGER) * 60
                        + CAST(substr("AppointmentTime", 4, 2) AS INTEGER) + "DurationMinutes" > 1440;
                UPDATE "SessionQueues" SET "NextTicketNumber" = 1 WHERE "NextTicketNumber" <= 0;
                UPDATE "QueueEntries" SET "TicketNumber" = "Id" WHERE "TicketNumber" <= 0;
                UPDATE "QueueEntries" SET "RecallCount" = 0 WHERE "RecallCount" < 0;
                UPDATE "NotificationOutbox" SET "AttemptCount" = 0 WHERE "AttemptCount" < 0;
                UPDATE "PaymentProviderEvents" SET "AmountMinor" = 0 WHERE "AmountMinor" < 0;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Users_Email",
                table: "Users",
                column: "Email");

            migrationBuilder.CreateIndex(
                name: "IX_Users_NormalizedEmail",
                table: "Users",
                column: "NormalizedEmail",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Users_NormalizedPhone",
                table: "Users",
                column: "NormalizedPhone",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Users_Phone",
                table: "Users",
                column: "Phone");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Users_FailedLoginCount",
                table: "Users",
                sql: "\"FailedLoginCount\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SessionQueues_NextTicket",
                table: "SessionQueues",
                sql: "\"NextTicketNumber\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SessionQueues_Status",
                table: "SessionQueues",
                sql: "\"Status\" IN ('NotStarted','Open','Paused','Closed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_QueueEntries_Status",
                table: "QueueEntries",
                sql: "\"Status\" IN ('Waiting','Called','InConsultation','Completed','Skipped','NoShow','Cancelled')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_QueueEntries_Ticket",
                table: "QueueEntries",
                sql: "\"TicketNumber\" > 0 AND \"RecallCount\" >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_Payments_TransactionReference",
                table: "Payments",
                column: "TransactionReference",
                unique: true,
                filter: "\"TransactionReference\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Payments_Amount",
                table: "Payments",
                sql: "CAST(\"Amount\" AS REAL) > 0 AND CAST(\"RefundedAmount\" AS REAL) >= 0 AND CAST(\"RefundedAmount\" AS REAL) <= CAST(\"Amount\" AS REAL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Payments_Purpose",
                table: "Payments",
                sql: "\"Purpose\" IN ('FullPayment','BookingDeposit','ClinicBalance')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentRefunds_Amount",
                table: "PaymentRefunds",
                sql: "CAST(\"Amount\" AS REAL) > 0");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRefundRequests_Provider_ProviderRefundReference",
                table: "PaymentRefundRequests",
                columns: new[] { "Provider", "ProviderRefundReference" },
                unique: true,
                filter: "\"ProviderRefundReference\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentRefundRequests_Status",
                table: "PaymentRefundRequests",
                sql: "\"Status\" IN ('RefundPending','Unknown','ProviderConfirmed','Refunded','Failed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentProviderEvents_Amount",
                table: "PaymentProviderEvents",
                sql: "\"AmountMinor\" >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_Provider_ProviderOrderReference",
                table: "PaymentAttempts",
                columns: new[] { "Provider", "ProviderOrderReference" },
                unique: true,
                filter: "\"ProviderOrderReference\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_Provider_ProviderTransactionReference",
                table: "PaymentAttempts",
                columns: new[] { "Provider", "ProviderTransactionReference" },
                unique: true,
                filter: "\"ProviderTransactionReference\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentAttempts_Purpose",
                table: "PaymentAttempts",
                sql: "\"Purpose\" IN ('FullPayment','BookingDeposit','ClinicBalance')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentAttempts_Reconciliation",
                table: "PaymentAttempts",
                sql: "\"ReconciliationStatus\" IN ('Clear','PendingReview')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentAttempts_Status",
                table: "PaymentAttempts",
                sql: "\"Status\" IN ('Created','Pending','Succeeded','Failed','Unknown','RequiresReconciliation','Cancelled','Expired')");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserID_IsRead_CreatedAt",
                table: "Notifications",
                columns: new[] { "UserID", "IsRead", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationOutbox_RecipientUserID_DeduplicationKey",
                table: "NotificationOutbox",
                columns: new[] { "RecipientUserID", "DeduplicationKey" },
                unique: true,
                filter: "\"DeduplicationKey\" IS NOT NULL AND \"RecipientUserID\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_NotificationOutbox_Attempts",
                table: "NotificationOutbox",
                sql: "\"AttemptCount\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_NotificationOutbox_Status",
                table: "NotificationOutbox",
                sql: "\"Status\" IN ('Pending','Processing','Sent','Failed','DeadLetter','Suppressed')");

            migrationBuilder.CreateIndex(
                name: "IX_DoctorSessions_DoctorID_ClinicID_SessionDate_StartTime",
                table: "DoctorSessions",
                columns: new[] { "DoctorID", "ClinicID", "SessionDate", "StartTime" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_DoctorSessions_MaxPatients",
                table: "DoctorSessions",
                sql: "\"MaxPatients\" IS NULL OR \"MaxPatients\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DoctorSessions_TimeRange",
                table: "DoctorSessions",
                sql: "\"EndTime\" > \"StartTime\"");

            migrationBuilder.CreateIndex(
                name: "IX_DoctorSchedules_DoctorID_ClinicID_DayOfWeek_StartTime",
                table: "DoctorSchedules",
                columns: new[] { "DoctorID", "ClinicID", "DayOfWeek", "StartTime" },
                unique: true,
                filter: "\"IsActive\" = 1");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DoctorSchedules_DayOfWeek",
                table: "DoctorSchedules",
                sql: "\"DayOfWeek\" BETWEEN 0 AND 6");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DoctorSchedules_MaxPatients",
                table: "DoctorSchedules",
                sql: "\"MaxPatients\" IS NULL OR \"MaxPatients\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DoctorSchedules_SlotDuration",
                table: "DoctorSchedules",
                sql: "\"SlotDurationMinutes\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DoctorSchedules_TimeRange",
                table: "DoctorSchedules",
                sql: "\"EndTime\" > \"StartTime\"");

            migrationBuilder.CreateIndex(
                name: "IX_DoctorScheduleExceptions_DoctorID_ClinicID_ExceptionDate",
                table: "DoctorScheduleExceptions",
                columns: new[] { "DoctorID", "ClinicID", "ExceptionDate" },
                unique: true,
                filter: "\"StartTime\" IS NULL AND \"IsAvailable\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_DoctorScheduleExceptions_DoctorID_ClinicID_ExceptionDate_StartTime",
                table: "DoctorScheduleExceptions",
                columns: new[] { "DoctorID", "ClinicID", "ExceptionDate", "StartTime" },
                unique: true,
                filter: "\"StartTime\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DoctorScheduleExceptions_TimeRange",
                table: "DoctorScheduleExceptions",
                sql: "(\"StartTime\" IS NULL AND \"EndTime\" IS NULL) OR (\"StartTime\" IS NOT NULL AND \"EndTime\" IS NOT NULL AND \"EndTime\" > \"StartTime\")");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DoctorClinics_MaxPatientsPerDay",
                table: "DoctorClinics",
                sql: "\"MaxPatientsPerDay\" IS NULL OR \"MaxPatientsPerDay\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ClinicPaymentPolicies_Model",
                table: "ClinicPaymentPolicies",
                sql: "\"CollectionModel\" IN ('PlatformFullAmount','ClinicDirect','BookingDeposit') AND \"DepositCalculationType\" IN ('FixedAmount','Percentage','None')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ClinicalNotes_Status",
                table: "ClinicalNotes",
                sql: "\"Status\" IN ('Draft','Finalized')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CareFollowUps_Status",
                table: "CareFollowUps",
                sql: "\"Status\" IN ('NeedsScheduling','NeedsRescheduling','MissedAppointment','Scheduled','Completed','Cancelled')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CareCases_Priority",
                table: "CareCases",
                sql: "\"Priority\" IN ('Routine','Watch','PriorityFollowUp')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CareCases_Status",
                table: "CareCases",
                sql: "\"Status\" IN ('Open','Monitoring','NeedsFollowUp','Closed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CareCaseMilestones_Status",
                table: "CareCaseMilestones",
                sql: "\"Status\" IN ('Pending','Completed','Cancelled')");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_BookedByUserID_IdempotencyKey",
                table: "Appointments",
                columns: new[] { "BookedByUserID", "IdempotencyKey" },
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_ClinicID_AppointmentDate",
                table: "Appointments",
                columns: new[] { "ClinicID", "AppointmentDate" });

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_HoldExpiresAt",
                table: "Appointments",
                column: "HoldExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_PatientID_AppointmentDate",
                table: "Appointments",
                columns: new[] { "PatientID", "AppointmentDate" });

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_RescheduledFromAppointmentID",
                table: "Appointments",
                column: "RescheduledFromAppointmentID",
                unique: true,
                filter: "\"RescheduledFromAppointmentID\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_SessionID_QueueNumber",
                table: "Appointments",
                columns: new[] { "SessionID", "QueueNumber" },
                unique: true,
                filter: "\"QueueNumber\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Appointments_HoldAfterCreate",
                table: "Appointments",
                sql: "\"HoldExpiresAt\" IS NULL OR \"HoldExpiresAt\" > \"CreatedAt\"");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Appointments_NoMidnightCross",
                table: "Appointments",
                sql: "CAST(substr(\"AppointmentTime\",1,2) AS INTEGER) * 60 + CAST(substr(\"AppointmentTime\",4,2) AS INTEGER) + \"DurationMinutes\" <= 1440");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Appointments_QueueNumber",
                table: "Appointments",
                sql: "\"QueueNumber\" IS NULL OR \"QueueNumber\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Appointments_RescheduledFrom",
                table: "Appointments",
                sql: "\"RescheduledFromAppointmentID\" IS NULL OR \"RescheduledFromAppointmentID\" <> \"AppointmentID\"");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AppointmentFinancialTerms_Model",
                table: "AppointmentFinancialTerms",
                sql: "\"CollectionModel\" IN ('PlatformFullAmount','ClinicDirect','BookingDeposit') AND \"DepositCalculationType\" IN ('FixedAmount','Percentage','None')");

            migrationBuilder.AddForeignKey(
                name: "FK_Appointments_BookingStatuses_BookingStatusID",
                table: "Appointments",
                column: "BookingStatusID",
                principalTable: "BookingStatuses",
                principalColumn: "BookingStatusID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Appointments_DoctorClinics_DoctorID_ClinicID",
                table: "Appointments",
                columns: new[] { "DoctorID", "ClinicID" },
                principalTable: "DoctorClinics",
                principalColumns: new[] { "DoctorID", "ClinicID" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Appointments_Patients_PatientID",
                table: "Appointments",
                column: "PatientID",
                principalTable: "Patients",
                principalColumn: "PatientID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_AppointmentStatusHistory_Appointments_AppointmentID",
                table: "AppointmentStatusHistory",
                column: "AppointmentID",
                principalTable: "Appointments",
                principalColumn: "AppointmentID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_AppointmentStatusHistory_BookingStatuses_BookingStatusID",
                table: "AppointmentStatusHistory",
                column: "BookingStatusID",
                principalTable: "BookingStatuses",
                principalColumn: "BookingStatusID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ClinicReceptionists_Clinics_ClinicID",
                table: "ClinicReceptionists",
                column: "ClinicID",
                principalTable: "Clinics",
                principalColumn: "ClinicID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ClinicReceptionists_Receptionists_ReceptionistID",
                table: "ClinicReceptionists",
                column: "ReceptionistID",
                principalTable: "Receptionists",
                principalColumn: "ReceptionistID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorClinics_Clinics_ClinicID",
                table: "DoctorClinics",
                column: "ClinicID",
                principalTable: "Clinics",
                principalColumn: "ClinicID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorClinics_Doctors_DoctorID",
                table: "DoctorClinics",
                column: "DoctorID",
                principalTable: "Doctors",
                principalColumn: "DoctorID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Doctors_Specializations_SpecializationID",
                table: "Doctors",
                column: "SpecializationID",
                principalTable: "Specializations",
                principalColumn: "SpecializationID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Doctors_Users_UserID",
                table: "Doctors",
                column: "UserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorScheduleExceptions_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorScheduleExceptions",
                columns: new[] { "DoctorID", "ClinicID" },
                principalTable: "DoctorClinics",
                principalColumns: new[] { "DoctorID", "ClinicID" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorSchedules_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorSchedules",
                columns: new[] { "DoctorID", "ClinicID" },
                principalTable: "DoctorClinics",
                principalColumns: new[] { "DoctorID", "ClinicID" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorSessions_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorSessions",
                columns: new[] { "DoctorID", "ClinicID" },
                principalTable: "DoctorClinics",
                principalColumns: new[] { "DoctorID", "ClinicID" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_NotificationOutbox_Users_RecipientUserID",
                table: "NotificationOutbox",
                column: "RecipientUserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_NotificationPreferences_Users_UserID",
                table: "NotificationPreferences",
                column: "UserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentRefunds_Payments_PaymentID",
                table: "PaymentRefunds",
                column: "PaymentID",
                principalTable: "Payments",
                principalColumn: "PaymentID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Payments_Appointments_AppointmentID",
                table: "Payments",
                column: "AppointmentID",
                principalTable: "Appointments",
                principalColumn: "AppointmentID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Payments_PaymentMethods_PaymentMethodID",
                table: "Payments",
                column: "PaymentMethodID",
                principalTable: "PaymentMethods",
                principalColumn: "PaymentMethodID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Payments_PaymentStatuses_PaymentStatusID",
                table: "Payments",
                column: "PaymentStatusID",
                principalTable: "PaymentStatuses",
                principalColumn: "PaymentStatusID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_QueueEntries_Doctors_DoctorId",
                table: "QueueEntries",
                column: "DoctorId",
                principalTable: "Doctors",
                principalColumn: "DoctorID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Receptionists_Users_UserID",
                table: "Receptionists",
                column: "UserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Reviews_Appointments_AppointmentID",
                table: "Reviews",
                column: "AppointmentID",
                principalTable: "Appointments",
                principalColumn: "AppointmentID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_UserRoles_Roles_RoleID",
                table: "UserRoles",
                column: "RoleID",
                principalTable: "Roles",
                principalColumn: "RoleID",
                onDelete: ReferentialAction.Restrict);
            // Round 8 coordinator raw SQL: patient-overlap + append-only triggers (second layer
            // behind AppDbContext.GuardAppendOnly; raw SQL/ExecuteUpdate bypass the guard).
            migrationBuilder.Sql("""
                CREATE TRIGGER IF NOT EXISTS "trg_Appointments_PatientNoOverlap_Insert"
                BEFORE INSERT ON "Appointments"
                WHEN NEW."BookingStatusID" IN (1, 2, 3, 4)
                BEGIN
                    SELECT RAISE(ABORT, 'patient_appointment_overlap')
                    WHERE EXISTS (
                        SELECT 1 FROM "Appointments" AS a
                        WHERE a."PatientID" = NEW."PatientID"
                          AND a."AppointmentDate" = NEW."AppointmentDate"
                          AND a."BookingStatusID" IN (1, 2, 3, 4)
                          AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) < (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER)) + NEW."DurationMinutes"
                          AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) + a."DurationMinutes" > (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER))
                    );
                END;
                CREATE TRIGGER IF NOT EXISTS "trg_Appointments_PatientNoOverlap_Update"
                BEFORE UPDATE OF "PatientID", "AppointmentDate", "AppointmentTime", "DurationMinutes", "BookingStatusID" ON "Appointments"
                WHEN NEW."BookingStatusID" IN (1, 2, 3, 4)
                BEGIN
                    SELECT RAISE(ABORT, 'patient_appointment_overlap')
                    WHERE EXISTS (
                        SELECT 1 FROM "Appointments" AS a
                        WHERE a."PatientID" = NEW."PatientID"
                          AND a."AppointmentDate" = NEW."AppointmentDate"
                          AND a."AppointmentID" <> NEW."AppointmentID"
                          AND a."BookingStatusID" IN (1, 2, 3, 4)
                          AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) < (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER)) + NEW."DurationMinutes"
                          AND (CAST(substr(a."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(a."AppointmentTime", 4, 2) AS INTEGER)) + a."DurationMinutes" > (CAST(substr(NEW."AppointmentTime", 1, 2) AS INTEGER) * 60 + CAST(substr(NEW."AppointmentTime", 4, 2) AS INTEGER))
                    );
                END;
                CREATE TRIGGER IF NOT EXISTS "trg_AuditLogs_NoUpdate" BEFORE UPDATE ON "AuditLogs"
                BEGIN SELECT RAISE(ABORT, 'Audit logs are append-only.'); END;
                CREATE TRIGGER IF NOT EXISTS "trg_AuditLogs_NoDelete" BEFORE DELETE ON "AuditLogs"
                BEGIN SELECT RAISE(ABORT, 'Audit logs are append-only.'); END;
                CREATE TRIGGER IF NOT EXISTS "trg_CareCaseHistories_NoUpdate" BEFORE UPDATE ON "CareCaseHistories"
                BEGIN SELECT RAISE(ABORT, 'Care case history is append-only.'); END;
                CREATE TRIGGER IF NOT EXISTS "trg_CareCaseHistories_NoDelete" BEFORE DELETE ON "CareCaseHistories"
                BEGIN SELECT RAISE(ABORT, 'Care case history is append-only.'); END;
                CREATE TRIGGER IF NOT EXISTS "trg_CareFollowUpEvents_NoUpdate" BEFORE UPDATE ON "CareFollowUpEvents"
                BEGIN SELECT RAISE(ABORT, 'Care follow-up events are append-only.'); END;
                CREATE TRIGGER IF NOT EXISTS "trg_CareFollowUpEvents_NoDelete" BEFORE DELETE ON "CareFollowUpEvents"
                BEGIN SELECT RAISE(ABORT, 'Care follow-up events are append-only.'); END;
                CREATE TRIGGER IF NOT EXISTS "trg_AppointmentFinancialTerms_NoUpdate" BEFORE UPDATE ON "AppointmentFinancialTerms"
                BEGIN SELECT RAISE(ABORT, 'Booking financial terms are immutable.'); END;
                CREATE TRIGGER IF NOT EXISTS "trg_AppointmentFinancialTerms_NoDelete" BEFORE DELETE ON "AppointmentFinancialTerms"
                BEGIN SELECT RAISE(ABORT, 'Booking financial terms are immutable.'); END;
                CREATE TRIGGER IF NOT EXISTS "trg_ClinicPaymentPolicies_NoDelete" BEFORE DELETE ON "ClinicPaymentPolicies"
                BEGIN SELECT RAISE(ABORT, 'Payment policies are versioned, not deleted.'); END;
                CREATE TRIGGER IF NOT EXISTS "trg_ClinicPaymentPolicies_NoUpdate" BEFORE UPDATE ON "ClinicPaymentPolicies"
                WHEN NOT (OLD."IsActive" = 1 AND NEW."IsActive" = 0
                    AND NEW."Id" IS OLD."Id" AND NEW."ClinicID" IS OLD."ClinicID"
                    AND NEW."CollectionModel" IS OLD."CollectionModel"
                    AND NEW."DepositCalculationType" IS OLD."DepositCalculationType"
                    AND NEW."FixedDepositMinor" IS OLD."FixedDepositMinor"
                    AND NEW."DepositPercentageBasisPoints" IS OLD."DepositPercentageBasisPoints"
                    AND NEW."Currency" IS OLD."Currency"
                    AND NEW."CashBookingEnabled" IS OLD."CashBookingEnabled"
                    AND NEW."OnlineBookingEnabled" IS OLD."OnlineBookingEnabled"
                    AND NEW."Version" IS OLD."Version" AND NEW."CreatedAtUtc" IS OLD."CreatedAtUtc")
                BEGIN SELECT RAISE(ABORT, 'Payment policies are versioned, not edited.'); END;
                """);

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Round 8: drop hand-added triggers first. Down is forward-only in practice:
            // it destroys Round 8 columns/data; restore from backup instead (see runbook).
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS "trg_ClinicPaymentPolicies_NoUpdate";
                DROP TRIGGER IF EXISTS "trg_ClinicPaymentPolicies_NoDelete";
                DROP TRIGGER IF EXISTS "trg_AppointmentFinancialTerms_NoDelete";
                DROP TRIGGER IF EXISTS "trg_AppointmentFinancialTerms_NoUpdate";
                DROP TRIGGER IF EXISTS "trg_CareFollowUpEvents_NoDelete";
                DROP TRIGGER IF EXISTS "trg_CareFollowUpEvents_NoUpdate";
                DROP TRIGGER IF EXISTS "trg_CareCaseHistories_NoDelete";
                DROP TRIGGER IF EXISTS "trg_CareCaseHistories_NoUpdate";
                DROP TRIGGER IF EXISTS "trg_AuditLogs_NoDelete";
                DROP TRIGGER IF EXISTS "trg_AuditLogs_NoUpdate";
                DROP TRIGGER IF EXISTS "trg_Appointments_PatientNoOverlap_Update";
                DROP TRIGGER IF EXISTS "trg_Appointments_PatientNoOverlap_Insert";
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_Appointments_BookingStatuses_BookingStatusID",
                table: "Appointments");

            migrationBuilder.DropForeignKey(
                name: "FK_Appointments_DoctorClinics_DoctorID_ClinicID",
                table: "Appointments");

            migrationBuilder.DropForeignKey(
                name: "FK_Appointments_Patients_PatientID",
                table: "Appointments");

            migrationBuilder.DropForeignKey(
                name: "FK_AppointmentStatusHistory_Appointments_AppointmentID",
                table: "AppointmentStatusHistory");

            migrationBuilder.DropForeignKey(
                name: "FK_AppointmentStatusHistory_BookingStatuses_BookingStatusID",
                table: "AppointmentStatusHistory");

            migrationBuilder.DropForeignKey(
                name: "FK_ClinicReceptionists_Clinics_ClinicID",
                table: "ClinicReceptionists");

            migrationBuilder.DropForeignKey(
                name: "FK_ClinicReceptionists_Receptionists_ReceptionistID",
                table: "ClinicReceptionists");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorClinics_Clinics_ClinicID",
                table: "DoctorClinics");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorClinics_Doctors_DoctorID",
                table: "DoctorClinics");

            migrationBuilder.DropForeignKey(
                name: "FK_Doctors_Specializations_SpecializationID",
                table: "Doctors");

            migrationBuilder.DropForeignKey(
                name: "FK_Doctors_Users_UserID",
                table: "Doctors");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorScheduleExceptions_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorScheduleExceptions");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorSchedules_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorSchedules");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorSessions_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorSessions");

            migrationBuilder.DropForeignKey(
                name: "FK_NotificationOutbox_Users_RecipientUserID",
                table: "NotificationOutbox");

            migrationBuilder.DropForeignKey(
                name: "FK_NotificationPreferences_Users_UserID",
                table: "NotificationPreferences");

            migrationBuilder.DropForeignKey(
                name: "FK_PaymentRefunds_Payments_PaymentID",
                table: "PaymentRefunds");

            migrationBuilder.DropForeignKey(
                name: "FK_Payments_Appointments_AppointmentID",
                table: "Payments");

            migrationBuilder.DropForeignKey(
                name: "FK_Payments_PaymentMethods_PaymentMethodID",
                table: "Payments");

            migrationBuilder.DropForeignKey(
                name: "FK_Payments_PaymentStatuses_PaymentStatusID",
                table: "Payments");

            migrationBuilder.DropForeignKey(
                name: "FK_QueueEntries_Doctors_DoctorId",
                table: "QueueEntries");

            migrationBuilder.DropForeignKey(
                name: "FK_Receptionists_Users_UserID",
                table: "Receptionists");

            migrationBuilder.DropForeignKey(
                name: "FK_Reviews_Appointments_AppointmentID",
                table: "Reviews");

            migrationBuilder.DropForeignKey(
                name: "FK_UserRoles_Roles_RoleID",
                table: "UserRoles");

            migrationBuilder.DropIndex(
                name: "IX_Users_Email",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_Users_NormalizedEmail",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_Users_NormalizedPhone",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_Users_Phone",
                table: "Users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Users_FailedLoginCount",
                table: "Users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SessionQueues_NextTicket",
                table: "SessionQueues");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SessionQueues_Status",
                table: "SessionQueues");

            migrationBuilder.DropCheckConstraint(
                name: "CK_QueueEntries_Status",
                table: "QueueEntries");

            migrationBuilder.DropCheckConstraint(
                name: "CK_QueueEntries_Ticket",
                table: "QueueEntries");

            migrationBuilder.DropIndex(
                name: "IX_Payments_TransactionReference",
                table: "Payments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Payments_Amount",
                table: "Payments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Payments_Purpose",
                table: "Payments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentRefunds_Amount",
                table: "PaymentRefunds");

            migrationBuilder.DropIndex(
                name: "IX_PaymentRefundRequests_Provider_ProviderRefundReference",
                table: "PaymentRefundRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentRefundRequests_Status",
                table: "PaymentRefundRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentProviderEvents_Amount",
                table: "PaymentProviderEvents");

            migrationBuilder.DropIndex(
                name: "IX_PaymentAttempts_Provider_ProviderOrderReference",
                table: "PaymentAttempts");

            migrationBuilder.DropIndex(
                name: "IX_PaymentAttempts_Provider_ProviderTransactionReference",
                table: "PaymentAttempts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentAttempts_Purpose",
                table: "PaymentAttempts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentAttempts_Reconciliation",
                table: "PaymentAttempts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentAttempts_Status",
                table: "PaymentAttempts");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserID_IsRead_CreatedAt",
                table: "Notifications");

            migrationBuilder.DropIndex(
                name: "IX_NotificationOutbox_RecipientUserID_DeduplicationKey",
                table: "NotificationOutbox");

            migrationBuilder.DropCheckConstraint(
                name: "CK_NotificationOutbox_Attempts",
                table: "NotificationOutbox");

            migrationBuilder.DropCheckConstraint(
                name: "CK_NotificationOutbox_Status",
                table: "NotificationOutbox");

            migrationBuilder.DropIndex(
                name: "IX_DoctorSessions_DoctorID_ClinicID_SessionDate_StartTime",
                table: "DoctorSessions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DoctorSessions_MaxPatients",
                table: "DoctorSessions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DoctorSessions_TimeRange",
                table: "DoctorSessions");

            migrationBuilder.DropIndex(
                name: "IX_DoctorSchedules_DoctorID_ClinicID_DayOfWeek_StartTime",
                table: "DoctorSchedules");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DoctorSchedules_DayOfWeek",
                table: "DoctorSchedules");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DoctorSchedules_MaxPatients",
                table: "DoctorSchedules");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DoctorSchedules_SlotDuration",
                table: "DoctorSchedules");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DoctorSchedules_TimeRange",
                table: "DoctorSchedules");

            migrationBuilder.DropIndex(
                name: "IX_DoctorScheduleExceptions_DoctorID_ClinicID_ExceptionDate",
                table: "DoctorScheduleExceptions");

            migrationBuilder.DropIndex(
                name: "IX_DoctorScheduleExceptions_DoctorID_ClinicID_ExceptionDate_StartTime",
                table: "DoctorScheduleExceptions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DoctorScheduleExceptions_TimeRange",
                table: "DoctorScheduleExceptions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DoctorClinics_MaxPatientsPerDay",
                table: "DoctorClinics");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ClinicPaymentPolicies_Model",
                table: "ClinicPaymentPolicies");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ClinicalNotes_Status",
                table: "ClinicalNotes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CareFollowUps_Status",
                table: "CareFollowUps");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CareCases_Priority",
                table: "CareCases");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CareCases_Status",
                table: "CareCases");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CareCaseMilestones_Status",
                table: "CareCaseMilestones");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_BookedByUserID_IdempotencyKey",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_ClinicID_AppointmentDate",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_HoldExpiresAt",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_PatientID_AppointmentDate",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_RescheduledFromAppointmentID",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_SessionID_QueueNumber",
                table: "Appointments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Appointments_HoldAfterCreate",
                table: "Appointments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Appointments_NoMidnightCross",
                table: "Appointments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Appointments_QueueNumber",
                table: "Appointments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Appointments_RescheduledFrom",
                table: "Appointments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AppointmentFinancialTerms_Model",
                table: "AppointmentFinancialTerms");

            migrationBuilder.DropColumn(
                name: "EmailVerificationIssuedAtUtc",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "FailedLoginCount",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "LockoutEndUtc",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "MustChangePassword",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "NormalizedEmail",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "NormalizedPhone",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "SecurityStamp",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "GatewayRequestSentAtUtc",
                table: "PaymentRefundRequests");

            migrationBuilder.DropColumn(
                name: "IsBookable",
                table: "DoctorSessions");

            migrationBuilder.DropColumn(
                name: "RecommendedDueAtUtc",
                table: "CareFollowUps");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "CareFollowUps");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                table: "Appointments");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "Appointments");

            migrationBuilder.AlterColumn<int>(
                name: "RoleID",
                table: "Roles",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .Annotation("Sqlite:Autoincrement", true);

            migrationBuilder.AlterColumn<int>(
                name: "PaymentStatusID",
                table: "PaymentStatuses",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .Annotation("Sqlite:Autoincrement", true);

            migrationBuilder.AlterColumn<int>(
                name: "PaymentMethodID",
                table: "PaymentMethods",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .Annotation("Sqlite:Autoincrement", true);

            migrationBuilder.AlterColumn<int>(
                name: "UserID",
                table: "NotificationPreferences",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .Annotation("Sqlite:Autoincrement", true);

            migrationBuilder.AlterColumn<int>(
                name: "GenderID",
                table: "Genders",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .Annotation("Sqlite:Autoincrement", true);

            migrationBuilder.AlterColumn<int>(
                name: "BookingStatusID",
                table: "BookingStatuses",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER")
                .Annotation("Sqlite:Autoincrement", true);

            migrationBuilder.CreateIndex(
                name: "IX_Users_Email",
                table: "Users",
                column: "Email",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Users_Phone",
                table: "Users",
                column: "Phone",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRefundRequests_Provider_ProviderRefundReference",
                table: "PaymentRefundRequests",
                columns: new[] { "Provider", "ProviderRefundReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_Provider_ProviderOrderReference",
                table: "PaymentAttempts",
                columns: new[] { "Provider", "ProviderOrderReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_Provider_ProviderTransactionReference",
                table: "PaymentAttempts",
                columns: new[] { "Provider", "ProviderTransactionReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserID",
                table: "Notifications",
                column: "UserID");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationPreferences_UserID",
                table: "NotificationPreferences",
                column: "UserID",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_NotificationOutbox_DeduplicationKey",
                table: "NotificationOutbox",
                column: "DeduplicationKey",
                unique: true,
                filter: "\"DeduplicationKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_DoctorSessions_DoctorID_ClinicID",
                table: "DoctorSessions",
                columns: new[] { "DoctorID", "ClinicID" });

            migrationBuilder.CreateIndex(
                name: "IX_DoctorSchedules_DoctorID_ClinicID",
                table: "DoctorSchedules",
                columns: new[] { "DoctorID", "ClinicID" });

            migrationBuilder.CreateIndex(
                name: "IX_DoctorScheduleExceptions_DoctorID_ClinicID",
                table: "DoctorScheduleExceptions",
                columns: new[] { "DoctorID", "ClinicID" });

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_BookedByUserID",
                table: "Appointments",
                column: "BookedByUserID");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_PatientID",
                table: "Appointments",
                column: "PatientID");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_RescheduledFromAppointmentID",
                table: "Appointments",
                column: "RescheduledFromAppointmentID");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_SessionID",
                table: "Appointments",
                column: "SessionID");

            migrationBuilder.AddForeignKey(
                name: "FK_Appointments_BookingStatuses_BookingStatusID",
                table: "Appointments",
                column: "BookingStatusID",
                principalTable: "BookingStatuses",
                principalColumn: "BookingStatusID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Appointments_DoctorClinics_DoctorID_ClinicID",
                table: "Appointments",
                columns: new[] { "DoctorID", "ClinicID" },
                principalTable: "DoctorClinics",
                principalColumns: new[] { "DoctorID", "ClinicID" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Appointments_Patients_PatientID",
                table: "Appointments",
                column: "PatientID",
                principalTable: "Patients",
                principalColumn: "PatientID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AppointmentStatusHistory_Appointments_AppointmentID",
                table: "AppointmentStatusHistory",
                column: "AppointmentID",
                principalTable: "Appointments",
                principalColumn: "AppointmentID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AppointmentStatusHistory_BookingStatuses_BookingStatusID",
                table: "AppointmentStatusHistory",
                column: "BookingStatusID",
                principalTable: "BookingStatuses",
                principalColumn: "BookingStatusID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_ClinicReceptionists_Clinics_ClinicID",
                table: "ClinicReceptionists",
                column: "ClinicID",
                principalTable: "Clinics",
                principalColumn: "ClinicID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_ClinicReceptionists_Receptionists_ReceptionistID",
                table: "ClinicReceptionists",
                column: "ReceptionistID",
                principalTable: "Receptionists",
                principalColumn: "ReceptionistID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorClinics_Clinics_ClinicID",
                table: "DoctorClinics",
                column: "ClinicID",
                principalTable: "Clinics",
                principalColumn: "ClinicID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorClinics_Doctors_DoctorID",
                table: "DoctorClinics",
                column: "DoctorID",
                principalTable: "Doctors",
                principalColumn: "DoctorID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Doctors_Specializations_SpecializationID",
                table: "Doctors",
                column: "SpecializationID",
                principalTable: "Specializations",
                principalColumn: "SpecializationID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Doctors_Users_UserID",
                table: "Doctors",
                column: "UserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorScheduleExceptions_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorScheduleExceptions",
                columns: new[] { "DoctorID", "ClinicID" },
                principalTable: "DoctorClinics",
                principalColumns: new[] { "DoctorID", "ClinicID" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorSchedules_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorSchedules",
                columns: new[] { "DoctorID", "ClinicID" },
                principalTable: "DoctorClinics",
                principalColumns: new[] { "DoctorID", "ClinicID" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorSessions_DoctorClinics_DoctorID_ClinicID",
                table: "DoctorSessions",
                columns: new[] { "DoctorID", "ClinicID" },
                principalTable: "DoctorClinics",
                principalColumns: new[] { "DoctorID", "ClinicID" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentRefunds_Payments_PaymentID",
                table: "PaymentRefunds",
                column: "PaymentID",
                principalTable: "Payments",
                principalColumn: "PaymentID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Payments_Appointments_AppointmentID",
                table: "Payments",
                column: "AppointmentID",
                principalTable: "Appointments",
                principalColumn: "AppointmentID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Payments_PaymentMethods_PaymentMethodID",
                table: "Payments",
                column: "PaymentMethodID",
                principalTable: "PaymentMethods",
                principalColumn: "PaymentMethodID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Payments_PaymentStatuses_PaymentStatusID",
                table: "Payments",
                column: "PaymentStatusID",
                principalTable: "PaymentStatuses",
                principalColumn: "PaymentStatusID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Receptionists_Users_UserID",
                table: "Receptionists",
                column: "UserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Reviews_Appointments_AppointmentID",
                table: "Reviews",
                column: "AppointmentID",
                principalTable: "Appointments",
                principalColumn: "AppointmentID",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_UserRoles_Roles_RoleID",
                table: "UserRoles",
                column: "RoleID",
                principalTable: "Roles",
                principalColumn: "RoleID",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
