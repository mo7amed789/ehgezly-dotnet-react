using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class DoctorInvitesAndSessionSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SourceExceptionID",
                table: "DoctorSessions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DoctorInvites",
                columns: table => new
                {
                    DoctorInviteID = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    InvitedEmail = table.Column<string>(type: "TEXT", nullable: true),
                    InvitedName = table.Column<string>(type: "TEXT", nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UsedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    UsedByDoctorID = table.Column<int>(type: "INTEGER", nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedByUserID = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DoctorInvites", x => x.DoctorInviteID);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DoctorSessions_SourceExceptionID",
                table: "DoctorSessions",
                column: "SourceExceptionID");

            migrationBuilder.CreateIndex(
                name: "IX_DoctorInvites_ExpiresAtUtc",
                table: "DoctorInvites",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_DoctorInvites_TokenHash",
                table: "DoctorInvites",
                column: "TokenHash",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_DoctorSessions_DoctorScheduleExceptions_SourceExceptionID",
                table: "DoctorSessions",
                column: "SourceExceptionID",
                principalTable: "DoctorScheduleExceptions",
                principalColumn: "ExceptionID",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_DoctorSessions_DoctorScheduleExceptions_SourceExceptionID",
                table: "DoctorSessions");

            migrationBuilder.DropTable(
                name: "DoctorInvites");

            migrationBuilder.DropIndex(
                name: "IX_DoctorSessions_SourceExceptionID",
                table: "DoctorSessions");

            migrationBuilder.DropColumn(
                name: "SourceExceptionID",
                table: "DoctorSessions");
        }
    }
}
