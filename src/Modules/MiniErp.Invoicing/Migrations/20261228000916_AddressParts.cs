using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Invoicing.Migrations
{
    /// <inheritdoc />
    public partial class AddressParts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "customer_city",
                schema: "invoicing",
                table: "posted_invoices",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "customer_postal_code",
                schema: "invoicing",
                table: "posted_invoices",
                type: "character varying(5)",
                maxLength: 5,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "customer_registration_no",
                schema: "invoicing",
                table: "posted_invoices",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "seller_city",
                schema: "invoicing",
                table: "posted_invoices",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "seller_postal_code",
                schema: "invoicing",
                table: "posted_invoices",
                type: "character varying(5)",
                maxLength: 5,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "customer_city",
                schema: "invoicing",
                table: "posted_invoices");

            migrationBuilder.DropColumn(
                name: "customer_postal_code",
                schema: "invoicing",
                table: "posted_invoices");

            migrationBuilder.DropColumn(
                name: "customer_registration_no",
                schema: "invoicing",
                table: "posted_invoices");

            migrationBuilder.DropColumn(
                name: "seller_city",
                schema: "invoicing",
                table: "posted_invoices");

            migrationBuilder.DropColumn(
                name: "seller_postal_code",
                schema: "invoicing",
                table: "posted_invoices");
        }
    }
}
