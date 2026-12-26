using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class CloseLinesOfCancelledOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Cancelling closes the lines from now on (BR-16). Orders cancelled before get the same, in every
            // tenant: a cancelled order has nothing shipped, so its whole quantity was given up.
            migrationBuilder.Sql("""
                UPDATE sales.sales_order_lines AS line
                SET quantity_closed = line.quantity - line.quantity_shipped
                FROM sales.sales_orders AS sales_order
                WHERE sales_order.id = line.order_id AND sales_order.tenant_id = line.tenant_id AND sales_order.status = 'Cancelled';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE sales.sales_order_lines AS line
                SET quantity_closed = 0
                FROM sales.sales_orders AS sales_order
                WHERE sales_order.id = line.order_id AND sales_order.tenant_id = line.tenant_id AND sales_order.status = 'Cancelled';
                """);
        }
    }
}
