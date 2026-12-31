using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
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
                ALTER TABLE sales.customers ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON sales.customers
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE sales.payment_terms ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON sales.payment_terms
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE sales.posted_shipment_lines ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON sales.posted_shipment_lines
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE sales.posted_shipment_reversal_lines ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON sales.posted_shipment_reversal_lines
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE sales.posted_shipment_reversals ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON sales.posted_shipment_reversals
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE sales.posted_shipments ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON sales.posted_shipments
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE sales.sales_order_lines ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON sales.sales_order_lines
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE sales.sales_orders ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON sales.sales_orders
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP POLICY tenant_isolation ON sales.customers;
                ALTER TABLE sales.customers DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON sales.payment_terms;
                ALTER TABLE sales.payment_terms DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON sales.posted_shipment_lines;
                ALTER TABLE sales.posted_shipment_lines DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON sales.posted_shipment_reversal_lines;
                ALTER TABLE sales.posted_shipment_reversal_lines DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON sales.posted_shipment_reversals;
                ALTER TABLE sales.posted_shipment_reversals DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON sales.posted_shipments;
                ALTER TABLE sales.posted_shipments DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON sales.sales_order_lines;
                ALTER TABLE sales.sales_order_lines DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON sales.sales_orders;
                ALTER TABLE sales.sales_orders DISABLE ROW LEVEL SECURITY;
                """);
        }
    }
}
