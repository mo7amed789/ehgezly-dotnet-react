using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Round6EDisplayAuth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DisplayRoomLabel",
                table: "SessionQueues",
                type: "TEXT",
                maxLength: 40,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "QueueDisplayDevices",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    DoctorSessionId = table.Column<int>(type: "INTEGER", nullable: false),
                    Label = table.Column<string>(type: "TEXT", maxLength: 60, nullable: true),
                    CreatedByUserId = table.Column<int>(type: "INTEGER", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PairingCodeHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    PairingExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PairingConsumedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    TokenIssuedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastSeenAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_QueueDisplayDevices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_QueueDisplayDevices_DoctorSessions_DoctorSessionId",
                        column: x => x.DoctorSessionId,
                        principalTable: "DoctorSessions",
                        principalColumn: "SessionID",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_QueueDisplayDevices_DoctorSessionId",
                table: "QueueDisplayDevices",
                column: "DoctorSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_QueueDisplayDevices_PairingCodeHash",
                table: "QueueDisplayDevices",
                column: "PairingCodeHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_QueueDisplayDevices_TokenHash",
                table: "QueueDisplayDevices",
                column: "TokenHash",
                unique: true,
                filter: "\"TokenHash\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "QueueDisplayDevices");

            migrationBuilder.DropColumn(
                name: "DisplayRoomLabel",
                table: "SessionQueues");
        }
    }
}
