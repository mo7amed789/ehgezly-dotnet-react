using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Round6AClinicQueues : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SessionQueues",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    DoctorSessionId = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    NextTicketNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    OpenedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    PausedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ClosedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Version = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SessionQueues", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SessionQueues_DoctorSessions_DoctorSessionId",
                        column: x => x.DoctorSessionId,
                        principalTable: "DoctorSessions",
                        principalColumn: "SessionID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "QueueEntries",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SessionQueueId = table.Column<int>(type: "INTEGER", nullable: false),
                    DoctorId = table.Column<int>(type: "INTEGER", nullable: false),
                    AppointmentId = table.Column<int>(type: "INTEGER", nullable: false),
                    TicketNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    JoinedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CalledAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ConsultationStartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ConsultationCompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    SkippedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastRecalledAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RecallCount = table.Column<int>(type: "INTEGER", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_QueueEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_QueueEntries_Appointments_AppointmentId",
                        column: x => x.AppointmentId,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentID",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_QueueEntries_SessionQueues_SessionQueueId",
                        column: x => x.SessionQueueId,
                        principalTable: "SessionQueues",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_QueueEntries_AppointmentId",
                table: "QueueEntries",
                column: "AppointmentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_QueueEntries_DoctorId_Status",
                table: "QueueEntries",
                columns: new[] { "DoctorId", "Status" },
                unique: true,
                filter: "\"Status\" IN ('Called', 'InConsultation')");

            migrationBuilder.CreateIndex(
                name: "IX_QueueEntries_SessionQueueId_Status_TicketNumber",
                table: "QueueEntries",
                columns: new[] { "SessionQueueId", "Status", "TicketNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_QueueEntries_SessionQueueId_TicketNumber",
                table: "QueueEntries",
                columns: new[] { "SessionQueueId", "TicketNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueues_DoctorSessionId",
                table: "SessionQueues",
                column: "DoctorSessionId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "QueueEntries");

            migrationBuilder.DropTable(
                name: "SessionQueues");
        }
    }
}
