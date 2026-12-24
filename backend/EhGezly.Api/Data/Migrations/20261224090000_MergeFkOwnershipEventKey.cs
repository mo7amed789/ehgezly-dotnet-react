using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <summary>
    /// Merge-round FK/ownership strengthening: RequestedClinicID and actor id
    /// columns become real FKs (SetNull for historical metadata, Restrict for
    /// authorship; no cascade deletes), Notifications.EventKey with a filtered
    /// unique index makes session-shrink notices exactly-once, and
    /// PaymentAttempts gains ActorUserId/ResolveReason/ResolvedByUserId
    /// (PaymentRefundRequests gains ActorUserId). Nullable orphan references
    /// are nulled first; non-nullable authorship orphans fail loudly rather
    /// than being silently rewritten. Append-only history actor columns
    /// (CareCaseHistories/CareFollowUpEvents/AuditLogs) stay snapshots.
    /// </summary>
    public partial class MergeFkOwnershipEventKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Null orphan optional references so the new FKs can be added.
            migrationBuilder.Sql("UPDATE \"Doctors\" SET \"RequestedClinicID\" = NULL WHERE \"RequestedClinicID\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"Clinics\" WHERE \"Clinics\".\"ClinicID\" = \"Doctors\".\"RequestedClinicID\")");
            migrationBuilder.Sql("UPDATE \"Doctors\" SET \"ReviewedByUserID\" = NULL WHERE \"ReviewedByUserID\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"Users\" WHERE \"Users\".\"UserID\" = \"Doctors\".\"ReviewedByUserID\")");
            migrationBuilder.Sql("UPDATE \"DoctorInvites\" SET \"UsedByDoctorID\" = NULL WHERE \"UsedByDoctorID\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"Doctors\" WHERE \"Doctors\".\"DoctorID\" = \"DoctorInvites\".\"UsedByDoctorID\")");
            migrationBuilder.Sql("UPDATE \"Appointments\" SET \"AttendanceConfirmedByUserID\" = NULL WHERE \"AttendanceConfirmedByUserID\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"Users\" WHERE \"Users\".\"UserID\" = \"Appointments\".\"AttendanceConfirmedByUserID\")");
            migrationBuilder.Sql("UPDATE \"NoShowStrikes\" SET \"RevokedByUserID\" = NULL WHERE \"RevokedByUserID\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"Users\" WHERE \"Users\".\"UserID\" = \"NoShowStrikes\".\"RevokedByUserID\")");
            migrationBuilder.Sql("UPDATE \"PaymentRefunds\" SET \"CreatedByUserID\" = NULL WHERE \"CreatedByUserID\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"Users\" WHERE \"Users\".\"UserID\" = \"PaymentRefunds\".\"CreatedByUserID\")");
            migrationBuilder.Sql("UPDATE \"QueueDisplayDevices\" SET \"CreatedByUserId\" = NULL WHERE \"CreatedByUserId\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"Users\" WHERE \"Users\".\"UserID\" = \"QueueDisplayDevices\".\"CreatedByUserId\")");
            migrationBuilder.Sql("UPDATE \"CareCaseMilestones\" SET \"CompletedByUserId\" = NULL WHERE \"CompletedByUserId\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"Users\" WHERE \"Users\".\"UserID\" = \"CareCaseMilestones\".\"CompletedByUserId\")");

            migrationBuilder.AddColumn<int>(
                name: "ActorUserId",
                table: "PaymentRefundRequests",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ActorUserId",
                table: "PaymentAttempts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResolveReason",
                table: "PaymentAttempts",
                type: "TEXT",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ResolvedByUserId",
                table: "PaymentAttempts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EventKey",
                table: "Notifications",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_QueueDisplayDevices_CreatedByUserId",
                table: "QueueDisplayDevices",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRefunds_CreatedByUserID",
                table: "PaymentRefunds",
                column: "CreatedByUserID");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRefundRequests_ActorUserId",
                table: "PaymentRefundRequests",
                column: "ActorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_ActorUserId",
                table: "PaymentAttempts",
                column: "ActorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentAttempts_ResolvedByUserId",
                table: "PaymentAttempts",
                column: "ResolvedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_PasswordResetLinks_CreatedByUserID",
                table: "PasswordResetLinks",
                column: "CreatedByUserID");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserID_RelatedAppointmentID_EventKey",
                table: "Notifications",
                columns: new[] { "UserID", "RelatedAppointmentID", "EventKey" },
                unique: true,
                filter: "\"EventKey\" IS NOT NULL AND \"RelatedAppointmentID\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_NoShowStrikes_RevokedByUserID",
                table: "NoShowStrikes",
                column: "RevokedByUserID");

            migrationBuilder.CreateIndex(
                name: "IX_Doctors_RequestedClinicID",
                table: "Doctors",
                column: "RequestedClinicID");

            migrationBuilder.CreateIndex(
                name: "IX_Doctors_ReviewedByUserID",
                table: "Doctors",
                column: "ReviewedByUserID");

            migrationBuilder.CreateIndex(
                name: "IX_DoctorInvites_CreatedByUserID",
                table: "DoctorInvites",
                column: "CreatedByUserID");

            migrationBuilder.CreateIndex(
                name: "IX_DoctorInvites_UsedByDoctorID",
                table: "DoctorInvites",
                column: "UsedByDoctorID");

            migrationBuilder.CreateIndex(
                name: "IX_ClinicalNotes_AuthorUserId",
                table: "ClinicalNotes",
                column: "AuthorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ClinicalNoteAddenda_AuthorUserId",
                table: "ClinicalNoteAddenda",
                column: "AuthorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUps_CreatedByUserId",
                table: "CareFollowUps",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCases_CreatedByUserId",
                table: "CareCases",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseNoteLinks_LinkedByUserId",
                table: "CareCaseNoteLinks",
                column: "LinkedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseMilestones_CompletedByUserId",
                table: "CareCaseMilestones",
                column: "CompletedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseMilestones_CreatedByUserId",
                table: "CareCaseMilestones",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseEncounterLinks_LinkedByUserId",
                table: "CareCaseEncounterLinks",
                column: "LinkedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_AttendanceConfirmedByUserID",
                table: "Appointments",
                column: "AttendanceConfirmedByUserID");

            migrationBuilder.AddForeignKey(
                name: "FK_Appointments_Users_AttendanceConfirmedByUserID",
                table: "Appointments",
                column: "AttendanceConfirmedByUserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_CareCaseEncounterLinks_Users_LinkedByUserId",
                table: "CareCaseEncounterLinks",
                column: "LinkedByUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CareCaseMilestones_Users_CompletedByUserId",
                table: "CareCaseMilestones",
                column: "CompletedByUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_CareCaseMilestones_Users_CreatedByUserId",
                table: "CareCaseMilestones",
                column: "CreatedByUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CareCaseNoteLinks_Users_LinkedByUserId",
                table: "CareCaseNoteLinks",
                column: "LinkedByUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CareCases_Users_CreatedByUserId",
                table: "CareCases",
                column: "CreatedByUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CareFollowUps_Users_CreatedByUserId",
                table: "CareFollowUps",
                column: "CreatedByUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ClinicalNoteAddenda_Users_AuthorUserId",
                table: "ClinicalNoteAddenda",
                column: "AuthorUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ClinicalNotes_Users_AuthorUserId",
                table: "ClinicalNotes",
                column: "AuthorUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorInvites_Doctors_UsedByDoctorID",
                table: "DoctorInvites",
                column: "UsedByDoctorID",
                principalTable: "Doctors",
                principalColumn: "DoctorID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorInvites_Users_CreatedByUserID",
                table: "DoctorInvites",
                column: "CreatedByUserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Doctors_Clinics_RequestedClinicID",
                table: "Doctors",
                column: "RequestedClinicID",
                principalTable: "Clinics",
                principalColumn: "ClinicID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Doctors_Users_ReviewedByUserID",
                table: "Doctors",
                column: "ReviewedByUserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_NoShowStrikes_Users_RevokedByUserID",
                table: "NoShowStrikes",
                column: "RevokedByUserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_PasswordResetLinks_Users_CreatedByUserID",
                table: "PasswordResetLinks",
                column: "CreatedByUserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentAttempts_Users_ActorUserId",
                table: "PaymentAttempts",
                column: "ActorUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentAttempts_Users_ResolvedByUserId",
                table: "PaymentAttempts",
                column: "ResolvedByUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentRefundRequests_Users_ActorUserId",
                table: "PaymentRefundRequests",
                column: "ActorUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentRefunds_Users_CreatedByUserID",
                table: "PaymentRefunds",
                column: "CreatedByUserID",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_QueueDisplayDevices_Users_CreatedByUserId",
                table: "QueueDisplayDevices",
                column: "CreatedByUserId",
                principalTable: "Users",
                principalColumn: "UserID",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Appointments_Users_AttendanceConfirmedByUserID",
                table: "Appointments");

            migrationBuilder.DropForeignKey(
                name: "FK_CareCaseEncounterLinks_Users_LinkedByUserId",
                table: "CareCaseEncounterLinks");

            migrationBuilder.DropForeignKey(
                name: "FK_CareCaseMilestones_Users_CompletedByUserId",
                table: "CareCaseMilestones");

            migrationBuilder.DropForeignKey(
                name: "FK_CareCaseMilestones_Users_CreatedByUserId",
                table: "CareCaseMilestones");

            migrationBuilder.DropForeignKey(
                name: "FK_CareCaseNoteLinks_Users_LinkedByUserId",
                table: "CareCaseNoteLinks");

            migrationBuilder.DropForeignKey(
                name: "FK_CareCases_Users_CreatedByUserId",
                table: "CareCases");

            migrationBuilder.DropForeignKey(
                name: "FK_CareFollowUps_Users_CreatedByUserId",
                table: "CareFollowUps");

            migrationBuilder.DropForeignKey(
                name: "FK_ClinicalNoteAddenda_Users_AuthorUserId",
                table: "ClinicalNoteAddenda");

            migrationBuilder.DropForeignKey(
                name: "FK_ClinicalNotes_Users_AuthorUserId",
                table: "ClinicalNotes");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorInvites_Doctors_UsedByDoctorID",
                table: "DoctorInvites");

            migrationBuilder.DropForeignKey(
                name: "FK_DoctorInvites_Users_CreatedByUserID",
                table: "DoctorInvites");

            migrationBuilder.DropForeignKey(
                name: "FK_Doctors_Clinics_RequestedClinicID",
                table: "Doctors");

            migrationBuilder.DropForeignKey(
                name: "FK_Doctors_Users_ReviewedByUserID",
                table: "Doctors");

            migrationBuilder.DropForeignKey(
                name: "FK_NoShowStrikes_Users_RevokedByUserID",
                table: "NoShowStrikes");

            migrationBuilder.DropForeignKey(
                name: "FK_PasswordResetLinks_Users_CreatedByUserID",
                table: "PasswordResetLinks");

            migrationBuilder.DropForeignKey(
                name: "FK_PaymentAttempts_Users_ActorUserId",
                table: "PaymentAttempts");

            migrationBuilder.DropForeignKey(
                name: "FK_PaymentAttempts_Users_ResolvedByUserId",
                table: "PaymentAttempts");

            migrationBuilder.DropForeignKey(
                name: "FK_PaymentRefundRequests_Users_ActorUserId",
                table: "PaymentRefundRequests");

            migrationBuilder.DropForeignKey(
                name: "FK_PaymentRefunds_Users_CreatedByUserID",
                table: "PaymentRefunds");

            migrationBuilder.DropForeignKey(
                name: "FK_QueueDisplayDevices_Users_CreatedByUserId",
                table: "QueueDisplayDevices");

            migrationBuilder.DropIndex(
                name: "IX_QueueDisplayDevices_CreatedByUserId",
                table: "QueueDisplayDevices");

            migrationBuilder.DropIndex(
                name: "IX_PaymentRefunds_CreatedByUserID",
                table: "PaymentRefunds");

            migrationBuilder.DropIndex(
                name: "IX_PaymentRefundRequests_ActorUserId",
                table: "PaymentRefundRequests");

            migrationBuilder.DropIndex(
                name: "IX_PaymentAttempts_ActorUserId",
                table: "PaymentAttempts");

            migrationBuilder.DropIndex(
                name: "IX_PaymentAttempts_ResolvedByUserId",
                table: "PaymentAttempts");

            migrationBuilder.DropIndex(
                name: "IX_PasswordResetLinks_CreatedByUserID",
                table: "PasswordResetLinks");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserID_RelatedAppointmentID_EventKey",
                table: "Notifications");

            migrationBuilder.DropIndex(
                name: "IX_NoShowStrikes_RevokedByUserID",
                table: "NoShowStrikes");

            migrationBuilder.DropIndex(
                name: "IX_Doctors_RequestedClinicID",
                table: "Doctors");

            migrationBuilder.DropIndex(
                name: "IX_Doctors_ReviewedByUserID",
                table: "Doctors");

            migrationBuilder.DropIndex(
                name: "IX_DoctorInvites_CreatedByUserID",
                table: "DoctorInvites");

            migrationBuilder.DropIndex(
                name: "IX_DoctorInvites_UsedByDoctorID",
                table: "DoctorInvites");

            migrationBuilder.DropIndex(
                name: "IX_ClinicalNotes_AuthorUserId",
                table: "ClinicalNotes");

            migrationBuilder.DropIndex(
                name: "IX_ClinicalNoteAddenda_AuthorUserId",
                table: "ClinicalNoteAddenda");

            migrationBuilder.DropIndex(
                name: "IX_CareFollowUps_CreatedByUserId",
                table: "CareFollowUps");

            migrationBuilder.DropIndex(
                name: "IX_CareCases_CreatedByUserId",
                table: "CareCases");

            migrationBuilder.DropIndex(
                name: "IX_CareCaseNoteLinks_LinkedByUserId",
                table: "CareCaseNoteLinks");

            migrationBuilder.DropIndex(
                name: "IX_CareCaseMilestones_CompletedByUserId",
                table: "CareCaseMilestones");

            migrationBuilder.DropIndex(
                name: "IX_CareCaseMilestones_CreatedByUserId",
                table: "CareCaseMilestones");

            migrationBuilder.DropIndex(
                name: "IX_CareCaseEncounterLinks_LinkedByUserId",
                table: "CareCaseEncounterLinks");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_AttendanceConfirmedByUserID",
                table: "Appointments");

            migrationBuilder.DropColumn(
                name: "ActorUserId",
                table: "PaymentRefundRequests");

            migrationBuilder.DropColumn(
                name: "ActorUserId",
                table: "PaymentAttempts");

            migrationBuilder.DropColumn(
                name: "ResolveReason",
                table: "PaymentAttempts");

            migrationBuilder.DropColumn(
                name: "ResolvedByUserId",
                table: "PaymentAttempts");

            migrationBuilder.DropColumn(
                name: "EventKey",
                table: "Notifications");
        }
    }
}
