using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class PostedShipments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "quantity_shipped",
                schema: "sales",
                table: "sales_order_lines",
                type: "numeric(18,3)",
                precision: 18,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateTable(
                name: "posted_shipments",
                schema: "sales",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    sales_order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sales_order_no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    customer_tax_id = table.Column<string>(type: "character(9)", fixedLength: true, maxLength: 9, nullable: false),
                    customer_address = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    warehouse_id = table.Column<Guid>(type: "uuid", nullable: false),
                    posted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    posted_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_shipments", x => x.id);
                    table.ForeignKey(
                        name: "fk_posted_shipments_customers_customer_id",
                        column: x => x.customer_id,
                        principalSchema: "sales",
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_posted_shipments_sales_orders_sales_order_id",
                        column: x => x.sales_order_id,
                        principalSchema: "sales",
                        principalTable: "sales_orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "posted_shipment_lines",
                schema: "sales",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    shipment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_no = table.Column<int>(type: "integer", nullable: false),
                    sales_order_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    item_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_shipment_lines", x => x.id);
                    table.ForeignKey(
                        name: "fk_posted_shipment_lines_posted_shipments_shipment_id",
                        column: x => x.shipment_id,
                        principalSchema: "sales",
                        principalTable: "posted_shipments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_posted_shipment_lines_sales_order_lines_sales_order_line_id",
                        column: x => x.sales_order_line_id,
                        principalSchema: "sales",
                        principalTable: "sales_order_lines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_sales_order_lines_shipped_within_quantity",
                schema: "sales",
                table: "sales_order_lines",
                sql: "quantity_shipped >= 0 AND quantity_shipped <= quantity");

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipment_lines_sales_order_line_id",
                schema: "sales",
                table: "posted_shipment_lines",
                column: "sales_order_line_id");

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipment_lines_shipment_id_line_no",
                schema: "sales",
                table: "posted_shipment_lines",
                columns: new[] { "shipment_id", "line_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipments_customer_id",
                schema: "sales",
                table: "posted_shipments",
                column: "customer_id");

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipments_sales_order_id",
                schema: "sales",
                table: "posted_shipments",
                column: "sales_order_id");

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipments_tenant_id_no",
                schema: "sales",
                table: "posted_shipments",
                columns: new[] { "tenant_id", "no" },
                unique: true);

            // ADR-0012: a posted shipment is only read and inserted, never changed or deleted (BR-06).
            migrationBuilder.Sql("""
                GRANT SELECT, INSERT ON sales.posted_shipments TO mini_erp_app;
                GRANT SELECT, INSERT ON sales.posted_shipment_lines TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "posted_shipment_lines",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "posted_shipments",
                schema: "sales");

            migrationBuilder.DropCheckConstraint(
                name: "ck_sales_order_lines_shipped_within_quantity",
                schema: "sales",
                table: "sales_order_lines");

            migrationBuilder.DropColumn(
                name: "quantity_shipped",
                schema: "sales",
                table: "sales_order_lines");
        }
    }
}
