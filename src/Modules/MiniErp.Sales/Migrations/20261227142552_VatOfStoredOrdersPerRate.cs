using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class VatOfStoredOrdersPerRate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // VAT of an order is calculated per rate from now on (BR-10). Orders stored before get the same, in
            // every tenant. PostgreSQL rounds a numeric away from zero, like the code.
            // The lock waits for requests that are changing an order, so the lines and the order are read together.
            // An order a few para below the largest amount could overflow; the migration then fails and changes nothing.
            migrationBuilder.Sql("""
                LOCK TABLE sales.sales_orders IN SHARE ROW EXCLUSIVE MODE;
                UPDATE sales.sales_orders AS sales_order
                SET vat_amount = per_order.vat, gross_amount = sales_order.net_amount + per_order.vat
                FROM (
                    SELECT tenant_id, order_id, sum(vat) AS vat
                    FROM (
                        SELECT tenant_id, order_id, round(sum(net_amount) * vat_percent / 100, 2) AS vat
                        FROM sales.sales_order_lines
                        GROUP BY tenant_id, order_id, vat_percent
                    ) AS per_rate
                    GROUP BY tenant_id, order_id
                ) AS per_order
                WHERE per_order.order_id = sales_order.id AND per_order.tenant_id = sales_order.tenant_id
                    AND per_order.vat <> sales_order.vat_amount;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Back to the sum of the lines' own VAT.
            migrationBuilder.Sql("""
                LOCK TABLE sales.sales_orders IN SHARE ROW EXCLUSIVE MODE;
                UPDATE sales.sales_orders AS sales_order
                SET vat_amount = per_order.vat, gross_amount = sales_order.net_amount + per_order.vat
                FROM (
                    SELECT tenant_id, order_id, sum(vat_amount) AS vat
                    FROM sales.sales_order_lines
                    GROUP BY tenant_id, order_id
                ) AS per_order
                WHERE per_order.order_id = sales_order.id AND per_order.tenant_id = sales_order.tenant_id
                    AND per_order.vat <> sales_order.vat_amount;
                """);
        }
    }
}
