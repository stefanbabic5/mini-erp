using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class UnitsOfMeasure : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "unit_of_measure_id",
                schema: "catalog",
                table: "items",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "units_of_measure",
                schema: "catalog",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    official_code = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_units_of_measure", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_items_unit_of_measure_id",
                schema: "catalog",
                table: "items",
                column: "unit_of_measure_id");

            migrationBuilder.CreateIndex(
                name: "ix_units_of_measure_tenant_id_code",
                schema: "catalog",
                table: "units_of_measure",
                columns: new[] { "tenant_id", "code" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_items_units_of_measure_unit_of_measure_id",
                schema: "catalog",
                table: "items",
                column: "unit_of_measure_id",
                principalSchema: "catalog",
                principalTable: "units_of_measure",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // ADR-0012: units are entered and changed, never deleted.
            migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON catalog.units_of_measure TO mini_erp_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_items_units_of_measure_unit_of_measure_id",
                schema: "catalog",
                table: "items");

            migrationBuilder.DropTable(
                name: "units_of_measure",
                schema: "catalog");

            migrationBuilder.DropIndex(
                name: "ix_items_unit_of_measure_id",
                schema: "catalog",
                table: "items");

            migrationBuilder.DropColumn(
                name: "unit_of_measure_id",
                schema: "catalog",
                table: "items");
        }
    }
}
