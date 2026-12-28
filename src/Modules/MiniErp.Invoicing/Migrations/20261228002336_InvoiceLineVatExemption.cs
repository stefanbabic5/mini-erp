using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class InvoiceLineVatExemption : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "vat_exemption_code",
                schema: "invoicing",
                table: "posted_invoice_lines",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "vat_exemption_text_en",
                schema: "invoicing",
                table: "posted_invoice_lines",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "vat_exemption_text_sr",
                schema: "invoicing",
                table: "posted_invoice_lines",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "vat_exemption_code",
                schema: "invoicing",
                table: "posted_invoice_lines");

            migrationBuilder.DropColumn(
                name: "vat_exemption_text_en",
                schema: "invoicing",
                table: "posted_invoice_lines");

            migrationBuilder.DropColumn(
                name: "vat_exemption_text_sr",
                schema: "invoicing",
                table: "posted_invoice_lines");
        }
    }
}
