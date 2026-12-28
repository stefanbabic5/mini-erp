using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class VatCategories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "category",
                schema: "catalog",
                table: "vat_exemption_reasons",
                type: "character varying(2)",
                maxLength: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "category",
                schema: "catalog",
                table: "vat_exemption_reasons");
        }
    }
}
