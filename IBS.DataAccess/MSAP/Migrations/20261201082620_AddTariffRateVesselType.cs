using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IBS.DataAccess.MSAP.Migrations
{
    /// <inheritdoc />
    public partial class AddTariffRateVesselType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_mmsi_tariff_rates_customer_id",
                schema: "msap",
                table: "mmsi_tariff_rates");

            migrationBuilder.AddColumn<string>(
                name: "vessel_type",
                schema: "msap",
                table: "mmsi_tariff_rates",
                type: "varchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_mmsi_tariff_rates_customer_id_terminal_id_service_id_as_of_",
                schema: "msap",
                table: "mmsi_tariff_rates",
                columns: new[] { "customer_id", "terminal_id", "service_id", "as_of_date", "vessel_type" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_mmsi_tariff_rates_customer_id_terminal_id_service_id_as_of_",
                schema: "msap",
                table: "mmsi_tariff_rates");

            migrationBuilder.DropColumn(
                name: "vessel_type",
                schema: "msap",
                table: "mmsi_tariff_rates");

            migrationBuilder.CreateIndex(
                name: "ix_mmsi_tariff_rates_customer_id",
                schema: "msap",
                table: "mmsi_tariff_rates",
                column: "customer_id");
        }
    }
}
