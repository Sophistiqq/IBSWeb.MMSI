using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IBS.DataAccess.MSAP.Migrations
{
    /// <inheritdoc />
    public partial class AddRateSpecialConditions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "split_across_schedule_tickets",
                schema: "msap",
                table: "mmsi_tariff_rates",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "is_split_package_tariff",
                schema: "msap",
                table: "mmsi_dispatch_tickets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "waive_baf_minimum_hours",
                schema: "msap",
                table: "mmsi_dispatch_tickets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "waive_minimum_hours",
                schema: "msap",
                table: "mmsi_baf_rates",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "split_across_schedule_tickets",
                schema: "msap",
                table: "mmsi_tariff_rates");

            migrationBuilder.DropColumn(
                name: "is_split_package_tariff",
                schema: "msap",
                table: "mmsi_dispatch_tickets");

            migrationBuilder.DropColumn(
                name: "waive_baf_minimum_hours",
                schema: "msap",
                table: "mmsi_dispatch_tickets");

            migrationBuilder.DropColumn(
                name: "waive_minimum_hours",
                schema: "msap",
                table: "mmsi_baf_rates");
        }
    }
}
