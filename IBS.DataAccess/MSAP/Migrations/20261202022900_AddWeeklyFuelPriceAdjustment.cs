using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IBS.DataAccess.MSAP.Migrations
{
    /// <inheritdoc />
    public partial class AddWeeklyFuelPriceAdjustment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "fuel_factor_liters",
                schema: "msap",
                table: "mmsi_tariff_rates",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "fuel_factor_liters",
                schema: "msap",
                table: "mmsi_baf_rates",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "mmsi_fuel_price_adjustments",
                schema: "msap",
                columns: table => new
                {
                    fuel_price_adjustment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    company = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    effective_date = table.Column<DateOnly>(type: "date", nullable: false),
                    price_change_per_liter = table.Column<decimal>(type: "numeric(10,2)", precision: 10, scale: 2, nullable: false),
                    cumulative_per_liter = table.Column<decimal>(type: "numeric(10,2)", precision: 10, scale: 2, nullable: false),
                    remarks = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    created_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    approved_by_user_id = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    approved_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    approved_at = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    updated_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    updated_at = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    affected_row_count = table.Column<int>(type: "integer", nullable: false),
                    rows_json = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_mmsi_fuel_price_adjustments", x => x.fuel_price_adjustment_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_mmsi_fuel_price_adjustments_company_approved_at",
                schema: "msap",
                table: "mmsi_fuel_price_adjustments",
                columns: new[] { "company", "approved_at" });

            migrationBuilder.CreateIndex(
                name: "ix_mmsi_fuel_price_adjustments_company_effective_date",
                schema: "msap",
                table: "mmsi_fuel_price_adjustments",
                columns: new[] { "company", "effective_date" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "mmsi_fuel_price_adjustments",
                schema: "msap");

            migrationBuilder.DropColumn(
                name: "fuel_factor_liters",
                schema: "msap",
                table: "mmsi_tariff_rates");

            migrationBuilder.DropColumn(
                name: "fuel_factor_liters",
                schema: "msap",
                table: "mmsi_baf_rates");
        }
    }
}
