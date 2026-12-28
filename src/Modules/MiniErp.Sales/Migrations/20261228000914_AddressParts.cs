using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class AddressParts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "customer_city",
                schema: "sales",
                table: "sales_orders",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "customer_postal_code",
                schema: "sales",
                table: "sales_orders",
                type: "character varying(5)",
                maxLength: 5,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "customer_registration_no",
                schema: "sales",
                table: "sales_orders",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "customer_city",
                schema: "sales",
                table: "posted_shipments",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "customer_postal_code",
                schema: "sales",
                table: "posted_shipments",
                type: "character varying(5)",
                maxLength: 5,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "city",
                schema: "sales",
                table: "customers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "postal_code",
                schema: "sales",
                table: "customers",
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
                schema: "sales",
                table: "sales_orders");

            migrationBuilder.DropColumn(
                name: "customer_postal_code",
                schema: "sales",
                table: "sales_orders");

            migrationBuilder.DropColumn(
                name: "customer_registration_no",
                schema: "sales",
                table: "sales_orders");

            migrationBuilder.DropColumn(
                name: "customer_city",
                schema: "sales",
                table: "posted_shipments");

            migrationBuilder.DropColumn(
                name: "customer_postal_code",
                schema: "sales",
                table: "posted_shipments");

            migrationBuilder.DropColumn(
                name: "city",
                schema: "sales",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "postal_code",
                schema: "sales",
                table: "customers");
        }
    }
}
