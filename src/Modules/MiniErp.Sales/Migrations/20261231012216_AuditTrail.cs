using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class AuditTrail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                -- Every change.
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON sales.customers
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON sales.payment_terms
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON sales.sales_orders
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON sales.sales_order_lines
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('id', 'order_id', '', '');

                -- Only changes past the application: its own come from actions that keep their user elsewhere (ADR-0030).
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON sales.posted_shipments
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON sales.posted_shipment_lines
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', 'shipment_id', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON sales.posted_shipment_reversals
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON sales.posted_shipment_reversal_lines
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', 'reversal_id', '', '');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER record_change ON sales.customers;
                DROP TRIGGER record_change ON sales.payment_terms;
                DROP TRIGGER record_change ON sales.sales_orders;
                DROP TRIGGER record_change ON sales.sales_order_lines;
                DROP TRIGGER record_change ON sales.posted_shipments;
                DROP TRIGGER record_change ON sales.posted_shipment_lines;
                DROP TRIGGER record_change ON sales.posted_shipment_reversals;
                DROP TRIGGER record_change ON sales.posted_shipment_reversal_lines;
                """);
        }
    }
}
