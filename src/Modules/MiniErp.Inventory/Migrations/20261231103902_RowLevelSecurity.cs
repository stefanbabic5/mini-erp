using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Inventory.Migrations
{
    /// <inheritdoc />
    public partial class RowLevelSecurity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                -- ADR-0031. The connection says for which tenant it works (DatabaseSession). One that does not gets an error.
                -- The owner is not bound by the policies: migrations and the functions of ADR-0030 and ADR-0031 work for every tenant.
                ALTER TABLE inventory.inventory_balances ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON inventory.inventory_balances
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE inventory.inventory_ledger_entries ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON inventory.inventory_ledger_entries
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE inventory.posted_adjustment_lines ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON inventory.posted_adjustment_lines
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE inventory.posted_adjustments ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON inventory.posted_adjustments
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE inventory.posted_receipt_lines ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON inventory.posted_receipt_lines
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE inventory.posted_receipts ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON inventory.posted_receipts
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE inventory.reservations ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON inventory.reservations
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE inventory.warehouses ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON inventory.warehouses
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP POLICY tenant_isolation ON inventory.inventory_balances;
                ALTER TABLE inventory.inventory_balances DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON inventory.inventory_ledger_entries;
                ALTER TABLE inventory.inventory_ledger_entries DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON inventory.posted_adjustment_lines;
                ALTER TABLE inventory.posted_adjustment_lines DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON inventory.posted_adjustments;
                ALTER TABLE inventory.posted_adjustments DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON inventory.posted_receipt_lines;
                ALTER TABLE inventory.posted_receipt_lines DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON inventory.posted_receipts;
                ALTER TABLE inventory.posted_receipts DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON inventory.reservations;
                ALTER TABLE inventory.reservations DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON inventory.warehouses;
                ALTER TABLE inventory.warehouses DISABLE ROW LEVEL SECURITY;
                """);
        }
    }
}
