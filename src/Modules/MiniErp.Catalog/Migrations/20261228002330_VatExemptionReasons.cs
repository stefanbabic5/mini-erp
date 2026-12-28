using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class VatExemptionReasons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "vat_exemption_reason_id",
                schema: "catalog",
                table: "items",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "vat_exemption_reasons",
                schema: "catalog",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    text_sr = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    text_en = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vat_exemption_reasons", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_items_vat_exemption_reason_id",
                schema: "catalog",
                table: "items",
                column: "vat_exemption_reason_id");

            migrationBuilder.CreateIndex(
                name: "ix_vat_exemption_reasons_tenant_id_code",
                schema: "catalog",
                table: "vat_exemption_reasons",
                columns: new[] { "tenant_id", "code" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_items_vat_exemption_reasons_vat_exemption_reason_id",
                schema: "catalog",
                table: "items",
                column: "vat_exemption_reason_id",
                principalSchema: "catalog",
                principalTable: "vat_exemption_reasons",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // ADR-0012: reasons are entered and changed, never deleted.
            migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON catalog.vat_exemption_reasons TO mini_erp_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_items_vat_exemption_reasons_vat_exemption_reason_id",
                schema: "catalog",
                table: "items");

            migrationBuilder.DropTable(
                name: "vat_exemption_reasons",
                schema: "catalog");

            migrationBuilder.DropIndex(
                name: "ix_items_vat_exemption_reason_id",
                schema: "catalog",
                table: "items");

            migrationBuilder.DropColumn(
                name: "vat_exemption_reason_id",
                schema: "catalog",
                table: "items");
        }
    }
}
