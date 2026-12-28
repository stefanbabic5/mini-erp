using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class UnitsOfMeasure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "unit_of_measure_code",
                schema: "invoicing",
                table: "posted_invoice_lines",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "unit_of_measure_official_code",
                schema: "invoicing",
                table: "posted_invoice_lines",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "unit_of_measure_code",
                schema: "invoicing",
                table: "posted_invoice_lines");

            migrationBuilder.DropColumn(
                name: "unit_of_measure_official_code",
                schema: "invoicing",
                table: "posted_invoice_lines");
        }
    }
}
