using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Inventory.Migrations
{
    /// <inheritdoc />
    public partial class StockAdjustments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "posted_adjustments",
                schema: "inventory",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    no = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    warehouse_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    posted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    posted_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_adjustments", x => x.id);
                    table.ForeignKey(
                        name: "fk_posted_adjustments_warehouses_warehouse_id",
                        column: x => x.warehouse_id,
                        principalSchema: "inventory",
                        principalTable: "warehouses",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "posted_adjustment_lines",
                schema: "inventory",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    adjustment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_no = table.Column<int>(type: "integer", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    item_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    entry_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_posted_adjustment_lines", x => x.id);
                    table.ForeignKey(
                        name: "fk_posted_adjustment_lines_posted_adjustments_adjustment_id",
                        column: x => x.adjustment_id,
                        principalSchema: "inventory",
                        principalTable: "posted_adjustments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_balances_on_hand_not_negative",
                schema: "inventory",
                table: "inventory_balances",
                sql: "on_hand >= 0");

            migrationBuilder.CreateIndex(
                name: "ix_posted_adjustment_lines_adjustment_id_line_no",
                schema: "inventory",
                table: "posted_adjustment_lines",
                columns: new[] { "adjustment_id", "line_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_posted_adjustments_tenant_id_no",
                schema: "inventory",
                table: "posted_adjustments",
                columns: new[] { "tenant_id", "no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_posted_adjustments_warehouse_id",
                schema: "inventory",
                table: "posted_adjustments",
                column: "warehouse_id");

            // ADR-0012: posted documents only take inserts (BR-06); the application role may not
            // change or delete them.
            migrationBuilder.Sql("""
                GRANT SELECT, INSERT ON inventory.posted_adjustments TO mini_erp_app;
                GRANT SELECT, INSERT ON inventory.posted_adjustment_lines TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "posted_adjustment_lines",
                schema: "inventory");

            migrationBuilder.DropTable(
                name: "posted_adjustments",
                schema: "inventory");

            migrationBuilder.DropCheckConstraint(
                name: "ck_inventory_balances_on_hand_not_negative",
                schema: "inventory",
                table: "inventory_balances");
        }
    }
}
