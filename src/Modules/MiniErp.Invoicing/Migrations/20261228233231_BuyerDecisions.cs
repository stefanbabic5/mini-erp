using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class BuyerDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "decision_comment",
                schema: "invoicing",
                table: "e_invoice_submissions",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "e_invoice_status_readings",
                schema: "invoicing",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    next_day = table.Column<DateOnly>(type: "date", nullable: false),
                    last_read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_e_invoice_status_readings", x => x.tenant_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_e_invoice_submissions_tenant_id_sales_invoice_id",
                schema: "invoicing",
                table: "e_invoice_submissions",
                columns: new[] { "tenant_id", "sales_invoice_id" });

            // The application role: ADR-0012. Written by hand.
            migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON invoicing.e_invoice_status_readings TO mini_erp_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "e_invoice_status_readings",
                schema: "invoicing");

            migrationBuilder.DropIndex(
                name: "ix_e_invoice_submissions_tenant_id_sales_invoice_id",
                schema: "invoicing",
                table: "e_invoice_submissions");

            migrationBuilder.DropColumn(
                name: "decision_comment",
                schema: "invoicing",
                table: "e_invoice_submissions");
        }
    }
}
