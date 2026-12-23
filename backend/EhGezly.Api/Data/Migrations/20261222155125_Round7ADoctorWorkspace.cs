using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Round7ADoctorWorkspace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CareCases",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PatientId = table.Column<int>(type: "INTEGER", nullable: false),
                    ClinicId = table.Column<int>(type: "INTEGER", nullable: false),
                    DoctorId = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedByUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Label = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ClosedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CareCases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CareCases_Clinics_ClinicId",
                        column: x => x.ClinicId,
                        principalTable: "Clinics",
                        principalColumn: "ClinicID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareCases_Doctors_DoctorId",
                        column: x => x.DoctorId,
                        principalTable: "Doctors",
                        principalColumn: "DoctorID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareCases_Patients_PatientId",
                        column: x => x.PatientId,
                        principalTable: "Patients",
                        principalColumn: "PatientID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CareFollowUps",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CareCaseId = table.Column<int>(type: "INTEGER", nullable: true),
                    PatientId = table.Column<int>(type: "INTEGER", nullable: false),
                    ClinicId = table.Column<int>(type: "INTEGER", nullable: false),
                    DoctorId = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceAppointmentId = table.Column<int>(type: "INTEGER", nullable: false),
                    BookedAppointmentId = table.Column<int>(type: "INTEGER", nullable: true),
                    DueAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Plan = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    CreatedByUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CareFollowUps", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CareFollowUps_Appointments_BookedAppointmentId",
                        column: x => x.BookedAppointmentId,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareFollowUps_Appointments_SourceAppointmentId",
                        column: x => x.SourceAppointmentId,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareFollowUps_CareCases_CareCaseId",
                        column: x => x.CareCaseId,
                        principalTable: "CareCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareFollowUps_Clinics_ClinicId",
                        column: x => x.ClinicId,
                        principalTable: "Clinics",
                        principalColumn: "ClinicID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareFollowUps_Doctors_DoctorId",
                        column: x => x.DoctorId,
                        principalTable: "Doctors",
                        principalColumn: "DoctorID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CareFollowUps_Patients_PatientId",
                        column: x => x.PatientId,
                        principalTable: "Patients",
                        principalColumn: "PatientID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClinicalNotes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AppointmentId = table.Column<int>(type: "INTEGER", nullable: false),
                    CareCaseId = table.Column<int>(type: "INTEGER", nullable: true),
                    PatientId = table.Column<int>(type: "INTEGER", nullable: false),
                    ClinicId = table.Column<int>(type: "INTEGER", nullable: false),
                    DoctorId = table.Column<int>(type: "INTEGER", nullable: false),
                    AuthorUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Body = table.Column<string>(type: "TEXT", maxLength: 20000, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    FinalizedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClinicalNotes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClinicalNotes_Appointments_AppointmentId",
                        column: x => x.AppointmentId,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ClinicalNotes_CareCases_CareCaseId",
                        column: x => x.CareCaseId,
                        principalTable: "CareCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ClinicalNotes_Clinics_ClinicId",
                        column: x => x.ClinicId,
                        principalTable: "Clinics",
                        principalColumn: "ClinicID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ClinicalNotes_Doctors_DoctorId",
                        column: x => x.DoctorId,
                        principalTable: "Doctors",
                        principalColumn: "DoctorID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ClinicalNotes_Patients_PatientId",
                        column: x => x.PatientId,
                        principalTable: "Patients",
                        principalColumn: "PatientID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClinicalNoteAddenda",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ClinicalNoteId = table.Column<int>(type: "INTEGER", nullable: false),
                    AuthorUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Body = table.Column<string>(type: "TEXT", maxLength: 20000, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClinicalNoteAddenda", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClinicalNoteAddenda_ClinicalNotes_ClinicalNoteId",
                        column: x => x.ClinicalNoteId,
                        principalTable: "ClinicalNotes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CareCases_ClinicId",
                table: "CareCases",
                column: "ClinicId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCases_DoctorId",
                table: "CareCases",
                column: "DoctorId");

            migrationBuilder.CreateIndex(
                name: "IX_CareCases_PatientId_ClinicId_DoctorId_Status",
                table: "CareCases",
                columns: new[] { "PatientId", "ClinicId", "DoctorId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUps_BookedAppointmentId",
                table: "CareFollowUps",
                column: "BookedAppointmentId");

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUps_CareCaseId",
                table: "CareFollowUps",
                column: "CareCaseId");

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUps_ClinicId",
                table: "CareFollowUps",
                column: "ClinicId");

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUps_DoctorId_ClinicId_Status_DueAtUtc",
                table: "CareFollowUps",
                columns: new[] { "DoctorId", "ClinicId", "Status", "DueAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUps_PatientId",
                table: "CareFollowUps",
                column: "PatientId");

            migrationBuilder.CreateIndex(
                name: "IX_CareFollowUps_SourceAppointmentId",
                table: "CareFollowUps",
                column: "SourceAppointmentId");

            migrationBuilder.CreateIndex(
                name: "IX_ClinicalNoteAddenda_ClinicalNoteId_CreatedAtUtc",
                table: "ClinicalNoteAddenda",
                columns: new[] { "ClinicalNoteId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ClinicalNotes_AppointmentId",
                table: "ClinicalNotes",
                column: "AppointmentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ClinicalNotes_CareCaseId",
                table: "ClinicalNotes",
                column: "CareCaseId");

            migrationBuilder.CreateIndex(
                name: "IX_ClinicalNotes_ClinicId",
                table: "ClinicalNotes",
                column: "ClinicId");

            migrationBuilder.CreateIndex(
                name: "IX_ClinicalNotes_DoctorId",
                table: "ClinicalNotes",
                column: "DoctorId");

            migrationBuilder.CreateIndex(
                name: "IX_ClinicalNotes_PatientId_ClinicId_DoctorId_CreatedAtUtc",
                table: "ClinicalNotes",
                columns: new[] { "PatientId", "ClinicId", "DoctorId", "CreatedAtUtc" });

            migrationBuilder.Sql("""
                CREATE TRIGGER trg_ClinicalNotes_Finalized_NoUpdate
                BEFORE UPDATE ON ClinicalNotes
                WHEN OLD.Status = 'Finalized'
                BEGIN
                    SELECT RAISE(ABORT, 'Finalized clinical notes are immutable.');
                END;
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER trg_ClinicalNotes_Finalized_NoDelete
                BEFORE DELETE ON ClinicalNotes
                WHEN OLD.Status = 'Finalized'
                BEGIN
                    SELECT RAISE(ABORT, 'Finalized clinical notes cannot be deleted.');
                END;
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER trg_ClinicalNoteAddenda_NoUpdate
                BEFORE UPDATE ON ClinicalNoteAddenda
                BEGIN
                    SELECT RAISE(ABORT, 'Clinical note addenda are append-only.');
                END;
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER trg_ClinicalNoteAddenda_NoDelete
                BEFORE DELETE ON ClinicalNoteAddenda
                BEGIN
                    SELECT RAISE(ABORT, 'Clinical note addenda cannot be deleted.');
                END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_ClinicalNoteAddenda_NoDelete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_ClinicalNoteAddenda_NoUpdate;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_ClinicalNotes_Finalized_NoDelete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_ClinicalNotes_Finalized_NoUpdate;");
            migrationBuilder.DropTable(
                name: "CareFollowUps");

            migrationBuilder.DropTable(
                name: "ClinicalNoteAddenda");

            migrationBuilder.DropTable(
                name: "ClinicalNotes");

            migrationBuilder.DropTable(
                name: "CareCases");
        }
    }
}
