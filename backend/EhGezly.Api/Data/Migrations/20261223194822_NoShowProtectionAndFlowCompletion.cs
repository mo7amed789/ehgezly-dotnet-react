using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class NoShowProtectionAndFlowCompletion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Patients_2",
                table: "Patients");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_BookingStatusID",
                table: "Appointments");

            migrationBuilder.AddColumn<DateTime>(
                name: "AttendanceConfirmationDeadlineUtc",
                table: "Appointments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AttendanceConfirmationPromptedAtUtc",
                table: "Appointments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AttendanceConfirmedAtUtc",
                table: "Appointments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AttendanceConfirmedByUserID",
                table: "Appointments",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "NoShowStrikes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserID = table.Column<int>(type: "INTEGER", nullable: false),
                    PatientID = table.Column<int>(type: "INTEGER", nullable: false),
                    AppointmentID = table.Column<int>(type: "INTEGER", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Points = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RevokedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RevokedByUserID = table.Column<int>(type: "INTEGER", nullable: true),
                    RevokeReason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NoShowStrikes", x => x.Id);
                    table.CheckConstraint("CK_NoShowStrikes_Expiry", "\"ExpiresAtUtc\" > \"CreatedAtUtc\"");
                    table.CheckConstraint("CK_NoShowStrikes_Kind", "\"Kind\" IN ('LateCancel','AutoCancelUnconfirmed','NoShow','QueueNoShow','AutoNoShow')");
                    table.CheckConstraint("CK_NoShowStrikes_Points", "\"Points\" > 0");
                    table.ForeignKey(
                        name: "FK_NoShowStrikes_Appointments_AppointmentID",
                        column: x => x.AppointmentID,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_NoShowStrikes_Patients_PatientID",
                        column: x => x.PatientID,
                        principalTable: "Patients",
                        principalColumn: "PatientID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_NoShowStrikes_Users_UserID",
                        column: x => x.UserID,
                        principalTable: "Users",
                        principalColumn: "UserID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_Patients_2",
                table: "Patients",
                sql: "[RelationshipType] IS NULL OR [RelationshipType] IN ('Self','Son','Daughter','Father','Mother','Spouse','Brother','Sister','Other')");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_BookingStatusID_AttendanceConfirmationDeadlineUtc",
                table: "Appointments",
                columns: new[] { "BookingStatusID", "AttendanceConfirmationDeadlineUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_NoShowStrikes_AppointmentID",
                table: "NoShowStrikes",
                column: "AppointmentID",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_NoShowStrikes_PatientID",
                table: "NoShowStrikes",
                column: "PatientID");

            migrationBuilder.CreateIndex(
                name: "IX_NoShowStrikes_UserID_ExpiresAtUtc",
                table: "NoShowStrikes",
                columns: new[] { "UserID", "ExpiresAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NoShowStrikes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Patients_2",
                table: "Patients");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_BookingStatusID_AttendanceConfirmationDeadlineUtc",
                table: "Appointments");

            migrationBuilder.DropColumn(
                name: "AttendanceConfirmationDeadlineUtc",
                table: "Appointments");

            migrationBuilder.DropColumn(
                name: "AttendanceConfirmationPromptedAtUtc",
                table: "Appointments");

            migrationBuilder.DropColumn(
                name: "AttendanceConfirmedAtUtc",
                table: "Appointments");

            migrationBuilder.DropColumn(
                name: "AttendanceConfirmedByUserID",
                table: "Appointments");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Patients_2",
                table: "Patients",
                sql: "[RelationshipType] IS NULL OR [RelationshipType] IN ('Self','Son','Daughter','Father','Mother','Spouse','Other')");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_BookingStatusID",
                table: "Appointments",
                column: "BookingStatusID");
        }
    }
}
