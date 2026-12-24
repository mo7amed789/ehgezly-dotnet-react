using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class DoctorOwnClinic : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "City",
                table: "Clinics",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CreatedByDoctorID",
                table: "Clinics",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Clinics_CreatedByDoctorID",
                table: "Clinics",
                column: "CreatedByDoctorID");

            migrationBuilder.AddForeignKey(
                name: "FK_Clinics_Doctors_CreatedByDoctorID",
                table: "Clinics",
                column: "CreatedByDoctorID",
                principalTable: "Doctors",
                principalColumn: "DoctorID",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Clinics_Doctors_CreatedByDoctorID",
                table: "Clinics");

            migrationBuilder.DropIndex(
                name: "IX_Clinics_CreatedByDoctorID",
                table: "Clinics");

            migrationBuilder.DropColumn(
                name: "City",
                table: "Clinics");

            migrationBuilder.DropColumn(
                name: "CreatedByDoctorID",
                table: "Clinics");
        }
    }
}
