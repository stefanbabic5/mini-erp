using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class EInvoiceSubmissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "e_invoice_submissions",
                schema: "invoicing",
                columns: table => new
                {
                    invoice_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    invoice_no = table.Column<string>(type: "character varying(35)", maxLength: 35, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_may_have_arrived = table.Column<bool>(type: "boolean", nullable: false),
                    sales_invoice_id = table.Column<long>(type: "bigint", nullable: true),
                    bank_account_no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    requested_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_e_invoice_submissions", x => x.invoice_id);
                    table.ForeignKey(
                        name: "fk_e_invoice_submissions_posted_invoices_invoice_id",
                        column: x => x.invoice_id,
                        principalSchema: "invoicing",
                        principalTable: "posted_invoices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "e_invoicing_keys",
                schema: "invoicing",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    encrypted = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_e_invoicing_keys", x => x.tenant_id);
                });

            migrationBuilder.CreateTable(
                name: "e_invoice_attempts",
                schema: "invoicing",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    invoice_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    requested_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    http_status = table.Column<int>(type: "integer", nullable: true),
                    error_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_e_invoice_attempts", x => x.id);
                    table.ForeignKey(
                        name: "fk_e_invoice_attempts_e_invoice_submissions_invoice_id",
                        column: x => x.invoice_id,
                        principalSchema: "invoicing",
                        principalTable: "e_invoice_submissions",
                        principalColumn: "invoice_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_e_invoice_attempts_invoice_id",
                schema: "invoicing",
                table: "e_invoice_attempts",
                column: "invoice_id");

            migrationBuilder.CreateIndex(
                name: "ix_e_invoice_submissions_tenant_id_status_invoice_id",
                schema: "invoicing",
                table: "e_invoice_submissions",
                columns: new[] { "tenant_id", "status", "invoice_id" });

            // What the code needs and nothing more (ADR-0012). Attempts are history and never change.
            migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON invoicing.e_invoicing_keys, invoicing.e_invoice_submissions TO mini_erp_app;");
            migrationBuilder.Sql("GRANT SELECT, INSERT ON invoicing.e_invoice_attempts TO mini_erp_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "e_invoice_attempts",
                schema: "invoicing");

            migrationBuilder.DropTable(
                name: "e_invoicing_keys",
                schema: "invoicing");

            migrationBuilder.DropTable(
                name: "e_invoice_submissions",
                schema: "invoicing");
        }
    }
}
