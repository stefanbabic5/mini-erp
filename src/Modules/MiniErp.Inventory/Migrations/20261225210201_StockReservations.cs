using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Inventory.Migrations
{
    /// <inheritdoc />
    public partial class StockReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "reservations",
                schema: "inventory",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    warehouse_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sales_order_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_reservations", x => x.id);
                    table.ForeignKey(
                        name: "fk_reservations_warehouses_warehouse_id",
                        column: x => x.warehouse_id,
                        principalSchema: "inventory",
                        principalTable: "warehouses",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_balances_reserved_within_on_hand",
                schema: "inventory",
                table: "inventory_balances",
                sql: "reserved >= 0 AND reserved <= on_hand");

            migrationBuilder.CreateIndex(
                name: "ix_reservations_tenant_id_sales_order_line_id",
                schema: "inventory",
                table: "reservations",
                columns: new[] { "tenant_id", "sales_order_line_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_reservations_warehouse_id",
                schema: "inventory",
                table: "reservations",
                column: "warehouse_id");

            // ADR-0012: a release inserts reservations. Nothing changes or removes them yet.
            migrationBuilder.Sql("""
                GRANT SELECT, INSERT ON inventory.reservations TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "reservations",
                schema: "inventory");

            migrationBuilder.DropCheckConstraint(
                name: "ck_inventory_balances_reserved_within_on_hand",
                schema: "inventory",
                table: "inventory_balances");
        }
    }
}
