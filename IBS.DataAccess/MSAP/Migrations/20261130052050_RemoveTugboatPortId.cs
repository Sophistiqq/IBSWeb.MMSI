using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IBS.DataAccess.MSAP.Migrations
{
    /// <inheritdoc />
    public partial class RemoveTugboatPortId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_mmsi_tugboats_mmsi_ports_port_id",
                schema: "msap",
                table: "mmsi_tugboats");

            migrationBuilder.DropIndex(
                name: "ix_mmsi_tugboats_port_id",
                schema: "msap",
                table: "mmsi_tugboats");

            migrationBuilder.DropColumn(
                name: "port_id",
                schema: "msap",
                table: "mmsi_tugboats");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "port_id",
                schema: "msap",
                table: "mmsi_tugboats",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "ix_mmsi_tugboats_port_id",
                schema: "msap",
                table: "mmsi_tugboats",
                column: "port_id");

            migrationBuilder.AddForeignKey(
                name: "fk_mmsi_tugboats_mmsi_ports_port_id",
                schema: "msap",
                table: "mmsi_tugboats",
                column: "port_id",
                principalSchema: "msap",
                principalTable: "mmsi_ports",
                principalColumn: "port_id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
