using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Inventory.Migrations
{
    /// <inheritdoc />
    public partial class ShipReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR-0012: a partial shipment lowers the reservation of its order line.
            migrationBuilder.Sql("""
                GRANT UPDATE ON inventory.reservations TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE UPDATE ON inventory.reservations FROM mini_erp_app;
                """);
        }
    }
}
