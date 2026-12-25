using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Inventory.Migrations
{
    /// <inheritdoc />
    public partial class RemoveReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR-0012: reopening or cancelling an order removes its reservations.
            migrationBuilder.Sql("""
                GRANT DELETE ON inventory.reservations TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE DELETE ON inventory.reservations FROM mini_erp_app;
                """);
        }
    }
}
