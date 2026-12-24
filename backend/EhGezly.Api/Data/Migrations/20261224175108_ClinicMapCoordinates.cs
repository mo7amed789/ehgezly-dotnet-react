using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <summary>
    /// Clinic map pin: two nullable REAL columns (Latitude/Longitude) plus a
    /// check constraint (both-or-neither, WGS84 ranges). Existing clinics keep
    /// a null pin; no data is rewritten.
    /// </summary>
    public partial class ClinicMapCoordinates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "Latitude",
                table: "Clinics",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Longitude",
                table: "Clinics",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Clinics_Coordinates",
                table: "Clinics",
                sql: "(\"Latitude\" IS NULL AND \"Longitude\" IS NULL) OR (\"Latitude\" BETWEEN -90 AND 90 AND \"Longitude\" BETWEEN -180 AND 180)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Clinics_Coordinates",
                table: "Clinics");

            migrationBuilder.DropColumn(
                name: "Latitude",
                table: "Clinics");

            migrationBuilder.DropColumn(
                name: "Longitude",
                table: "Clinics");
        }
    }
}
