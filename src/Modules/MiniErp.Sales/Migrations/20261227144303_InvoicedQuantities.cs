using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class InvoicedQuantities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "quantity_invoiced",
                schema: "sales",
                table: "sales_order_lines",
                type: "numeric(18,3)",
                precision: 18,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddCheckConstraint(
                name: "ck_sales_order_lines_invoiced_within_shipped",
                schema: "sales",
                table: "sales_order_lines",
                sql: "quantity_invoiced >= 0 AND quantity_invoiced <= quantity_shipped");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_sales_order_lines_invoiced_within_shipped",
                schema: "sales",
                table: "sales_order_lines");

            migrationBuilder.DropColumn(
                name: "quantity_invoiced",
                schema: "sales",
                table: "sales_order_lines");
        }
    }
}
