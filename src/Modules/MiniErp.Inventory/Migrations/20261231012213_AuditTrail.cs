using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Inventory.Migrations
{
    /// <inheritdoc />
    public partial class AuditTrail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                -- Every change.
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON inventory.warehouses
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('id', '', '', '');

                -- Only changes past the application: its own come from actions that keep their user elsewhere (ADR-0030).
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON inventory.inventory_balances
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('item_id,warehouse_id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON inventory.reservations
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON inventory.inventory_ledger_entries
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON inventory.posted_receipts
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON inventory.posted_receipt_lines
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', 'receipt_id', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON inventory.posted_adjustments
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON inventory.posted_adjustment_lines
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', 'adjustment_id', '', '');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER record_change ON inventory.warehouses;
                DROP TRIGGER record_change ON inventory.inventory_balances;
                DROP TRIGGER record_change ON inventory.reservations;
                DROP TRIGGER record_change ON inventory.inventory_ledger_entries;
                DROP TRIGGER record_change ON inventory.posted_receipts;
                DROP TRIGGER record_change ON inventory.posted_receipt_lines;
                DROP TRIGGER record_change ON inventory.posted_adjustments;
                DROP TRIGGER record_change ON inventory.posted_adjustment_lines;
                """);
        }
    }
}
