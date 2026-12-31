using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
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
                ALTER TABLE invoicing.e_invoice_attempts ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.e_invoice_attempts
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.e_invoice_status_readings ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.e_invoice_status_readings
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.e_invoice_submissions ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.e_invoice_submissions
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.e_invoicing_keys ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.e_invoicing_keys
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.posted_credit_memo_line_shipments ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.posted_credit_memo_line_shipments
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.posted_credit_memo_lines ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.posted_credit_memo_lines
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.posted_credit_memo_vat_amounts ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.posted_credit_memo_vat_amounts
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.posted_credit_memos ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.posted_credit_memos
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.posted_invoice_line_shipments ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.posted_invoice_line_shipments
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.posted_invoice_lines ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.posted_invoice_lines
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.posted_invoice_vat_amounts ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.posted_invoice_vat_amounts
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE invoicing.posted_invoices ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON invoicing.posted_invoices
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP POLICY tenant_isolation ON invoicing.e_invoice_attempts;
                ALTER TABLE invoicing.e_invoice_attempts DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.e_invoice_status_readings;
                ALTER TABLE invoicing.e_invoice_status_readings DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.e_invoice_submissions;
                ALTER TABLE invoicing.e_invoice_submissions DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.e_invoicing_keys;
                ALTER TABLE invoicing.e_invoicing_keys DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.posted_credit_memo_line_shipments;
                ALTER TABLE invoicing.posted_credit_memo_line_shipments DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.posted_credit_memo_lines;
                ALTER TABLE invoicing.posted_credit_memo_lines DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.posted_credit_memo_vat_amounts;
                ALTER TABLE invoicing.posted_credit_memo_vat_amounts DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.posted_credit_memos;
                ALTER TABLE invoicing.posted_credit_memos DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.posted_invoice_line_shipments;
                ALTER TABLE invoicing.posted_invoice_line_shipments DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.posted_invoice_lines;
                ALTER TABLE invoicing.posted_invoice_lines DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.posted_invoice_vat_amounts;
                ALTER TABLE invoicing.posted_invoice_vat_amounts DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON invoicing.posted_invoices;
                ALTER TABLE invoicing.posted_invoices DISABLE ROW LEVEL SECURITY;
                """);
        }
    }
}
