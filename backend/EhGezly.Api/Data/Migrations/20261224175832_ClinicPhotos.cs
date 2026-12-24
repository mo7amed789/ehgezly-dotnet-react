using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EhGezly.Api.Data.Migrations
{
    /// <summary>
    /// Clinic location photos: new ClinicPhotos table only (FK to Clinics,
    /// cascade on clinic delete, kind/sort-order check constraints). No
    /// existing table or row is touched; no photo is seeded.
    /// </summary>
    public partial class ClinicPhotos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ClinicPhotos",
                columns: table => new
                {
                    ClinicPhotoID = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ClinicID = table.Column<int>(type: "INTEGER", nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    SourceName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Attribution = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    CaptionAr = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    CaptionEn = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClinicPhotos", x => x.ClinicPhotoID);
                    table.CheckConstraint("CK_ClinicPhotos_Kind", "\"Kind\" IN ('Facade','Entrance','Landmark','Street','Other')");
                    table.CheckConstraint("CK_ClinicPhotos_SortOrder", "\"SortOrder\" >= 0");
                    table.ForeignKey(
                        name: "FK_ClinicPhotos_Clinics_ClinicID",
                        column: x => x.ClinicID,
                        principalTable: "Clinics",
                        principalColumn: "ClinicID",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ClinicPhotos_ClinicID_SortOrder",
                table: "ClinicPhotos",
                columns: new[] { "ClinicID", "SortOrder" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClinicPhotos");
        }
    }
}
