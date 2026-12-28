using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Platform.Migrations
{
    /// <inheritdoc />
    public partial class AddressParts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "city",
                schema: "platform",
                table: "company_information",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "postal_code",
                schema: "platform",
                table: "company_information",
                type: "character varying(5)",
                maxLength: 5,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "city",
                schema: "platform",
                table: "company_information");

            migrationBuilder.DropColumn(
                name: "postal_code",
                schema: "platform",
                table: "company_information");
        }
    }
}
