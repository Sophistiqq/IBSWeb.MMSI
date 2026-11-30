using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IBS.DataAccess.MSAP.Migrations
{
    /// <inheritdoc />
    public partial class DropLegacyMsapRecIdAndCustomerAddressLines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_vessels");

            migrationBuilder.DropColumn(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_tugboats");

            migrationBuilder.DropColumn(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_tugboat_owners");

            migrationBuilder.DropColumn(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_tug_masters");

            migrationBuilder.DropColumn(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_terminals");

            migrationBuilder.DropColumn(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_services");

            migrationBuilder.DropColumn(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_principals");

            migrationBuilder.DropColumn(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_ports");

            migrationBuilder.DropColumn(
                name: "address1",
                schema: "msap",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "address2",
                schema: "msap",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "address3",
                schema: "msap",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "msap_recid",
                schema: "msap",
                table: "customers");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_vessels",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_tugboats",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_tugboat_owners",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_tug_masters",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_terminals",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_services",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_principals",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "msap_recid",
                schema: "msap",
                table: "mmsi_ports",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "address1",
                schema: "msap",
                table: "customers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "address2",
                schema: "msap",
                table: "customers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "address3",
                schema: "msap",
                table: "customers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "msap_recid",
                schema: "msap",
                table: "customers",
                type: "varchar(10)",
                maxLength: 10,
                nullable: true);
        }
    }
}
