using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Contactor.Web.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduleSunTimes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "OffKind",
                table: "Schedule",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OffOffsetMinutes",
                table: "Schedule",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OnKind",
                table: "Schedule",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OnOffsetMinutes",
                table: "Schedule",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Schedule_Sun",
                table: "Schedule",
                sql: "\"OnKind\" IN (0, 1, 2) AND \"OffKind\" IN (0, 1, 2) AND \"OnOffsetMinutes\" BETWEEN -120 AND 120 AND \"OffOffsetMinutes\" BETWEEN -120 AND 120 AND (\"OnKind\" <> 0 OR \"OnOffsetMinutes\" = 0) AND (\"OffKind\" <> 0 OR \"OffOffsetMinutes\" = 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Schedule_Sun",
                table: "Schedule");

            migrationBuilder.DropColumn(
                name: "OffKind",
                table: "Schedule");

            migrationBuilder.DropColumn(
                name: "OffOffsetMinutes",
                table: "Schedule");

            migrationBuilder.DropColumn(
                name: "OnKind",
                table: "Schedule");

            migrationBuilder.DropColumn(
                name: "OnOffsetMinutes",
                table: "Schedule");
        }
    }
}
