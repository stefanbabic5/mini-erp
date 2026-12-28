using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class VatCategories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "vat_exemption_category",
                schema: "invoicing",
                table: "posted_invoice_lines",
                type: "character varying(2)",
                maxLength: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "vat_exemption_category",
                schema: "invoicing",
                table: "posted_invoice_lines");
        }
    }
}
