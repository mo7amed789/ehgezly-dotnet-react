using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Round7BCaseManagement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CareCases_DoctorId",
                table: "CareCases");

            migrationBuilder.AddColumn<int>(
                name: "LastMissedAppointmentId",
                table: "CareFollowUps",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastMissedAtUtc",
                table: "CareFollowUps",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastMissedKind",
                table: "CareFollowUps",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClosedOutcome",
                table: "CareCases",
                type: "TEXT",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastReopenedAtUtc",
                table: "CareCases",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OngoingPlan",
                table: "CareCases",
                type: "TEXT",
                maxLength: 4000,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Priority",
                table: "CareCases",
                type: "TEXT",
                maxLength: 24,
                nullable: false,
                defaultValue: "Routine");

            migrationBuilder.AddColumn<int>(
                name: "ReopenCount",
                table: "CareCases",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "SourceAppointmentId",
                table: "CareCases",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Summary",
                table: "CareCases",
                type: "TEXT",
                maxLength: 4000,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<long>(
                name: "Version",
                table: "CareCases",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.CreateTable(
                name: "CareCaseEncounterLinks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CareCaseId = table.Column<int>(type: "INTEGER", nullable: false),
                    AppointmentId = table.Column<int>(type: "INTEGER", nullable: false),
                    LinkedByUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    LinkedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CareCaseEncounterLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CareCaseEncounterLinks_Appointments_AppointmentId",
                        column: x => x.AppointmentId,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareCaseEncounterLinks_CareCases_CareCaseId",
                        column: x => x.CareCaseId,
                        principalTable: "CareCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CareCaseHistories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CareCaseId = table.Column<int>(type: "INTEGER", nullable: false),
                    EventType = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    FromStatus = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                    ToStatus = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                    FromPriority = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                    ToPriority = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                    Outcome = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    ActorUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CareCaseHistories", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CareCaseHistories_CareCases_CareCaseId",
                        column: x => x.CareCaseId,
                        principalTable: "CareCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CareCaseMilestones",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CareCaseId = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    TargetDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    LinkedAppointmentId = table.Column<int>(type: "INTEGER", nullable: true),
                    CreatedByUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CompletedByUserId = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CareCaseMilestones", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CareCaseMilestones_Appointments_LinkedAppointmentId",
                        column: x => x.LinkedAppointmentId,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareCaseMilestones_CareCases_CareCaseId",
                        column: x => x.CareCaseId,
                        principalTable: "CareCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CareCaseNoteLinks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CareCaseId = table.Column<int>(type: "INTEGER", nullable: false),
                    ClinicalNoteId = table.Column<int>(type: "INTEGER", nullable: false),
                    LinkedByUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    LinkedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CareCaseNoteLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CareCaseNoteLinks_CareCases_CareCaseId",
                        column: x => x.CareCaseId,
                        principalTable: "CareCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareCaseNoteLinks_ClinicalNotes_ClinicalNoteId",
                        column: x => x.ClinicalNoteId,
                        principalTable: "ClinicalNotes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CareFollowUpEvents",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CareFollowUpId = table.Column<int>(type: "INTEGER", nullable: false),
                    EventType = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    FromStatus = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                    ToStatus = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                    AppointmentId = table.Column<int>(type: "INTEGER", nullable: true),
                    ActorUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CareFollowUpEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CareFollowUpEvents_Appointments_AppointmentId",
                        column: x => x.AppointmentId,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareFollowUpEvents_CareFollowUps_CareFollowUpId",
                        column: x => x.CareFollowUpId,
                        principalTable: "CareFollowUps",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUps_LastMissedAppointmentId",
                table: "CareFollowUps",
                column: "LastMissedAppointmentId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCases_DoctorId_ClinicId_Status_UpdatedAtUtc",
                table: "CareCases",
                columns: new[] { "DoctorId", "ClinicId", "Status", "UpdatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CareCases_SourceAppointmentId",
                table: "CareCases",
                column: "SourceAppointmentId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseEncounterLinks_AppointmentId",
                table: "CareCaseEncounterLinks",
                column: "AppointmentId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseEncounterLinks_CareCaseId_AppointmentId",
                table: "CareCaseEncounterLinks",
                columns: new[] { "CareCaseId", "AppointmentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseHistories_CareCaseId_CreatedAtUtc",
                table: "CareCaseHistories",
                columns: new[] { "CareCaseId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseMilestones_CareCaseId_Status_TargetDate",
                table: "CareCaseMilestones",
                columns: new[] { "CareCaseId", "Status", "TargetDate" });

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseMilestones_LinkedAppointmentId",
                table: "CareCaseMilestones",
                column: "LinkedAppointmentId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseNoteLinks_CareCaseId_ClinicalNoteId",
                table: "CareCaseNoteLinks",
                columns: new[] { "CareCaseId", "ClinicalNoteId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CareCaseNoteLinks_ClinicalNoteId",
                table: "CareCaseNoteLinks",
                column: "ClinicalNoteId");

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUpEvents_AppointmentId",
                table: "CareFollowUpEvents",
                column: "AppointmentId");

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUpEvents_CareFollowUpId_CreatedAtUtc",
                table: "CareFollowUpEvents",
                columns: new[] { "CareFollowUpId", "CreatedAtUtc" });

            migrationBuilder.AddForeignKey(
                name: "FK_CareCases_Appointments_SourceAppointmentId",
                table: "CareCases",
                column: "SourceAppointmentId",
                principalTable: "Appointments",
                principalColumn: "AppointmentID",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CareFollowUps_Appointments_LastMissedAppointmentId",
                table: "CareFollowUps",
                column: "LastMissedAppointmentId",
                principalTable: "Appointments",
                principalColumn: "AppointmentID",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CareCases_Appointments_SourceAppointmentId",
                table: "CareCases");

            migrationBuilder.DropForeignKey(
                name: "FK_CareFollowUps_Appointments_LastMissedAppointmentId",
                table: "CareFollowUps");

            migrationBuilder.DropTable(
                name: "CareCaseEncounterLinks");

            migrationBuilder.DropTable(
                name: "CareCaseHistories");

            migrationBuilder.DropTable(
                name: "CareCaseMilestones");

            migrationBuilder.DropTable(
                name: "CareCaseNoteLinks");

            migrationBuilder.DropTable(
                name: "CareFollowUpEvents");

            migrationBuilder.DropIndex(
                name: "IX_CareFollowUps_LastMissedAppointmentId",
                table: "CareFollowUps");

            migrationBuilder.DropIndex(
                name: "IX_CareCases_DoctorId_ClinicId_Status_UpdatedAtUtc",
                table: "CareCases");

            migrationBuilder.DropIndex(
                name: "IX_CareCases_SourceAppointmentId",
                table: "CareCases");

            migrationBuilder.DropColumn(
                name: "LastMissedAppointmentId",
                table: "CareFollowUps");

            migrationBuilder.DropColumn(
                name: "LastMissedAtUtc",
                table: "CareFollowUps");

            migrationBuilder.DropColumn(
                name: "LastMissedKind",
                table: "CareFollowUps");

            migrationBuilder.DropColumn(
                name: "ClosedOutcome",
                table: "CareCases");

            migrationBuilder.DropColumn(
                name: "LastReopenedAtUtc",
                table: "CareCases");

            migrationBuilder.DropColumn(
                name: "OngoingPlan",
                table: "CareCases");

            migrationBuilder.DropColumn(
                name: "Priority",
                table: "CareCases");

            migrationBuilder.DropColumn(
                name: "ReopenCount",
                table: "CareCases");

            migrationBuilder.DropColumn(
                name: "SourceAppointmentId",
                table: "CareCases");

            migrationBuilder.DropColumn(
                name: "Summary",
                table: "CareCases");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "CareCases");

            migrationBuilder.CreateIndex(
                name: "IX_CareCases_DoctorId",
                table: "CareCases",
                column: "DoctorId");
        }
    }
}
