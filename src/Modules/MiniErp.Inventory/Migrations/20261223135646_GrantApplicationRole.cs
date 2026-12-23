using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Inventory.Migrations
{
    /// <inheritdoc />
    public partial class GrantApplicationRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR-0012: the application role reads and writes rows; only the owner changes the schema.
            // The ledger (BR-01) and posted documents (BR-06) only take inserts: the database itself
            // refuses to change or delete them. Balances are a projection of the ledger, so a balance
            // row is never deleted (ADR-0004). A warehouse without ledger entries may be (BR-12).
            migrationBuilder.Sql("""
                GRANT USAGE ON SCHEMA inventory TO mini_erp_app;
                GRANT SELECT, INSERT, UPDATE, DELETE ON inventory.warehouses TO mini_erp_app;
                GRANT SELECT, INSERT, UPDATE ON inventory.inventory_balances TO mini_erp_app;
                GRANT SELECT, INSERT ON inventory.inventory_ledger_entries TO mini_erp_app;
                GRANT SELECT, INSERT ON inventory.posted_receipts TO mini_erp_app;
                GRANT SELECT, INSERT ON inventory.posted_receipt_lines TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE ALL ON inventory.posted_receipt_lines FROM mini_erp_app;
                REVOKE ALL ON inventory.posted_receipts FROM mini_erp_app;
                REVOKE ALL ON inventory.inventory_ledger_entries FROM mini_erp_app;
                REVOKE ALL ON inventory.inventory_balances FROM mini_erp_app;
                REVOKE ALL ON inventory.warehouses FROM mini_erp_app;
                REVOKE USAGE ON SCHEMA inventory FROM mini_erp_app;
                """);
        }
    }
}
