using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class InitialInvoicing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "invoicing");

            migrationBuilder.CreateTable(
                name: "posted_invoices",
                schema: "invoicing",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    no = table.Column<string>(type: "character varying(35)", maxLength: 35, nullable: false),
                    posting_date = table.Column<DateOnly>(type: "date", nullable: false),
                    sales_order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sales_order_no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    seller_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    seller_tax_id = table.Column<string>(type: "character(9)", fixedLength: true, maxLength: 9, nullable: false),
                    seller_registration_no = table.Column<string>(type: "character(8)", fixedLength: true, maxLength: 8, nullable: false),
                    seller_address = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    customer_tax_id = table.Column<string>(type: "character(9)", fixedLength: true, maxLength: 9, nullable: false),
                    customer_address = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    net_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    vat_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    gross_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    posted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    posted_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_invoices", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "posted_invoice_lines",
                schema: "invoicing",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    invoice_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_no = table.Column<int>(type: "integer", nullable: false),
                    sales_order_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    item_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    unit_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    vat_rate = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    vat_percent = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false),
                    net_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_invoice_lines", x => x.id);
                    table.ForeignKey(
                        name: "fk_posted_invoice_lines_posted_invoices_invoice_id",
                        column: x => x.invoice_id,
                        principalSchema: "invoicing",
                        principalTable: "posted_invoices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "posted_invoice_vat_amounts",
                schema: "invoicing",
                columns: table => new
                {
                    invoice_id = table.Column<Guid>(type: "uuid", nullable: false),
                    vat_rate = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    vat_percent = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    net_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    vat_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_invoice_vat_amounts", x => new { x.invoice_id, x.vat_rate, x.vat_percent });
                    table.ForeignKey(
                        name: "fk_posted_invoice_vat_amounts_posted_invoices_invoice_id",
                        column: x => x.invoice_id,
                        principalSchema: "invoicing",
                        principalTable: "posted_invoices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "posted_invoice_line_shipments",
                schema: "invoicing",
                columns: table => new
                {
                    invoice_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    shipment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    shipment_no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    shipped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_invoice_line_shipments", x => new { x.invoice_line_id, x.shipment_id });
                    table.ForeignKey(
                        name: "fk_posted_invoice_line_shipments_posted_invoice_lines_invoice_",
                        column: x => x.invoice_line_id,
                        principalSchema: "invoicing",
                        principalTable: "posted_invoice_lines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_posted_invoice_lines_invoice_id_line_no",
                schema: "invoicing",
                table: "posted_invoice_lines",
                columns: new[] { "invoice_id", "line_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_posted_invoices_sales_order_id",
                schema: "invoicing",
                table: "posted_invoices",
                column: "sales_order_id");

            migrationBuilder.CreateIndex(
                name: "ix_posted_invoices_tenant_id_no",
                schema: "invoicing",
                table: "posted_invoices",
                columns: new[] { "tenant_id", "no" },
                unique: true);

            // ADR-0012: a posted invoice is only read and inserted, never changed or deleted (BR-06).
            migrationBuilder.Sql("""
                GRANT USAGE ON SCHEMA invoicing TO mini_erp_app;
                GRANT SELECT, INSERT ON invoicing.posted_invoices TO mini_erp_app;
                GRANT SELECT, INSERT ON invoicing.posted_invoice_lines TO mini_erp_app;
                GRANT SELECT, INSERT ON invoicing.posted_invoice_line_shipments TO mini_erp_app;
                GRANT SELECT, INSERT ON invoicing.posted_invoice_vat_amounts TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "posted_invoice_line_shipments",
                schema: "invoicing");

            migrationBuilder.DropTable(
                name: "posted_invoice_vat_amounts",
                schema: "invoicing");

            migrationBuilder.DropTable(
                name: "posted_invoice_lines",
                schema: "invoicing");

            migrationBuilder.DropTable(
                name: "posted_invoices",
                schema: "invoicing");
        }
    }
}
