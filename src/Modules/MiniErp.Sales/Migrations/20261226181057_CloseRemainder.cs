using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class CloseRemainder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_sales_order_lines_shipped_within_quantity",
                schema: "sales",
                table: "sales_order_lines");

            migrationBuilder.AddColumn<decimal>(
                name: "quantity_closed",
                schema: "sales",
                table: "sales_order_lines",
                type: "numeric(18,3)",
                precision: 18,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddCheckConstraint(
                name: "ck_sales_order_lines_shipped_and_closed_within_quantity",
                schema: "sales",
                table: "sales_order_lines",
                sql: "quantity_shipped >= 0 AND quantity_closed >= 0 AND quantity_shipped + quantity_closed <= quantity");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_sales_order_lines_shipped_and_closed_within_quantity",
                schema: "sales",
                table: "sales_order_lines");

            migrationBuilder.DropColumn(
                name: "quantity_closed",
                schema: "sales",
                table: "sales_order_lines");

            migrationBuilder.AddCheckConstraint(
                name: "ck_sales_order_lines_shipped_within_quantity",
                schema: "sales",
                table: "sales_order_lines",
                sql: "quantity_shipped >= 0 AND quantity_shipped <= quantity");
        }
    }
}
