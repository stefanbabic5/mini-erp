using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class AuditTrail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                -- Every change.
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.e_invoicing_keys
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('tenant_id', '', 'encrypted', '');

                -- Only changes past the application: its own come from actions that keep their user elsewhere (ADR-0030).
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.posted_invoices
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.posted_invoice_lines
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', 'invoice_id', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.posted_invoice_vat_amounts
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('invoice_id,vat_rate,vat_percent', 'invoice_id', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.posted_invoice_line_shipments
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('invoice_line_id,shipment_id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.posted_credit_memos
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.posted_credit_memo_lines
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', 'credit_memo_id', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.posted_credit_memo_vat_amounts
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('credit_memo_id,vat_rate,vat_percent', 'credit_memo_id', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.posted_credit_memo_line_shipments
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('credit_memo_line_id,shipment_id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.e_invoice_submissions
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.e_invoice_attempts
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('id', 'submission_id', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON invoicing.e_invoice_status_readings
                    FOR EACH ROW WHEN (coalesce(current_setting('app.origin', true), '') = '')
                    EXECUTE FUNCTION platform.record_change('tenant_id', '', '', '');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER record_change ON invoicing.e_invoicing_keys;
                DROP TRIGGER record_change ON invoicing.posted_invoices;
                DROP TRIGGER record_change ON invoicing.posted_invoice_lines;
                DROP TRIGGER record_change ON invoicing.posted_invoice_vat_amounts;
                DROP TRIGGER record_change ON invoicing.posted_invoice_line_shipments;
                DROP TRIGGER record_change ON invoicing.posted_credit_memos;
                DROP TRIGGER record_change ON invoicing.posted_credit_memo_lines;
                DROP TRIGGER record_change ON invoicing.posted_credit_memo_vat_amounts;
                DROP TRIGGER record_change ON invoicing.posted_credit_memo_line_shipments;
                DROP TRIGGER record_change ON invoicing.e_invoice_submissions;
                DROP TRIGGER record_change ON invoicing.e_invoice_attempts;
                DROP TRIGGER record_change ON invoicing.e_invoice_status_readings;
                """);
        }
    }
}
