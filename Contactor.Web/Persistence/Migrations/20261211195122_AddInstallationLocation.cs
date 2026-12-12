using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Contactor.Web.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddInstallationLocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "Latitude",
                table: "Installation",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LocationCityId",
                table: "Installation",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Longitude",
                table: "Installation",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Installation_Location",
                table: "Installation",
                sql: "(\"Latitude\" IS NULL AND \"Longitude\" IS NULL AND \"LocationCityId\" IS NULL) OR (\"Latitude\" IS NOT NULL AND \"Longitude\" IS NOT NULL AND \"Latitude\" BETWEEN -90 AND 90 AND \"Longitude\" BETWEEN -180 AND 180)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Installation_Location",
                table: "Installation");

            migrationBuilder.DropColumn(
                name: "Latitude",
                table: "Installation");

            migrationBuilder.DropColumn(
                name: "LocationCityId",
                table: "Installation");

            migrationBuilder.DropColumn(
                name: "Longitude",
                table: "Installation");
        }
    }
}
