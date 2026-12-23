using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Inventory.Migrations
{
    /// <inheritdoc />
    public partial class WarehouseBlocking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "is_blocked",
                schema: "inventory",
                table: "warehouses",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "is_blocked",
                schema: "inventory",
                table: "warehouses");
        }
    }
}
