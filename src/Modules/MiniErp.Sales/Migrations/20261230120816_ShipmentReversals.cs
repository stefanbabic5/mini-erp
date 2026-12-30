using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class ShipmentReversals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "posted_shipment_reversals",
                schema: "sales",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    shipment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    shipment_no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    sales_order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sales_order_no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    warehouse_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    posted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    posted_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_shipment_reversals", x => x.id);
                    table.ForeignKey(
                        name: "fk_posted_shipment_reversals_posted_shipments_shipment_id",
                        column: x => x.shipment_id,
                        principalSchema: "sales",
                        principalTable: "posted_shipments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_posted_shipment_reversals_sales_orders_sales_order_id",
                        column: x => x.sales_order_id,
                        principalSchema: "sales",
                        principalTable: "sales_orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "posted_shipment_reversal_lines",
                schema: "sales",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reversal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_no = table.Column<int>(type: "integer", nullable: false),
                    shipment_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    shipment_line_no = table.Column<int>(type: "integer", nullable: false),
                    sales_order_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    item_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_shipment_reversal_lines", x => x.id);
                    table.ForeignKey(
                        name: "fk_posted_shipment_reversal_lines_posted_shipment_lines_shipme",
                        column: x => x.shipment_line_id,
                        principalSchema: "sales",
                        principalTable: "posted_shipment_lines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_posted_shipment_reversal_lines_posted_shipment_reversals_re",
                        column: x => x.reversal_id,
                        principalSchema: "sales",
                        principalTable: "posted_shipment_reversals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipment_reversal_lines_reversal_id_line_no",
                schema: "sales",
                table: "posted_shipment_reversal_lines",
                columns: new[] { "reversal_id", "line_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipment_reversal_lines_shipment_line_id",
                schema: "sales",
                table: "posted_shipment_reversal_lines",
                column: "shipment_line_id");

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipment_reversals_sales_order_id",
                schema: "sales",
                table: "posted_shipment_reversals",
                column: "sales_order_id");

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipment_reversals_shipment_id",
                schema: "sales",
                table: "posted_shipment_reversals",
                column: "shipment_id");

            migrationBuilder.CreateIndex(
                name: "ix_posted_shipment_reversals_tenant_id_no",
                schema: "sales",
                table: "posted_shipment_reversals",
                columns: new[] { "tenant_id", "no" },
                unique: true);

            // The API reads and adds reversals, but never changes them (BR-06, ADR-0012).
            migrationBuilder.Sql("GRANT SELECT, INSERT ON sales.posted_shipment_reversals, sales.posted_shipment_reversal_lines TO mini_erp_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "posted_shipment_reversal_lines",
                schema: "sales");

            migrationBuilder.DropTable(
                name: "posted_shipment_reversals",
                schema: "sales");
        }
    }
}
