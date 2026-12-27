using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class PaymentTerms : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "payment_due_days",
                schema: "sales",
                table: "sales_orders",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "payment_terms_code",
                schema: "sales",
                table: "sales_orders",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "payment_terms_id",
                schema: "sales",
                table: "customers",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "payment_terms",
                schema: "sales",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    due_days = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payment_terms", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_customers_payment_terms_id",
                schema: "sales",
                table: "customers",
                column: "payment_terms_id");

            migrationBuilder.CreateIndex(
                name: "ix_payment_terms_tenant_id_code",
                schema: "sales",
                table: "payment_terms",
                columns: new[] { "tenant_id", "code" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_customers_payment_terms_payment_terms_id",
                schema: "sales",
                table: "customers",
                column: "payment_terms_id",
                principalSchema: "sales",
                principalTable: "payment_terms",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // ADR-0012: payment terms are entered and changed, never deleted.
            migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON sales.payment_terms TO mini_erp_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_customers_payment_terms_payment_terms_id",
                schema: "sales",
                table: "customers");

            migrationBuilder.DropTable(
                name: "payment_terms",
                schema: "sales");

            migrationBuilder.DropIndex(
                name: "ix_customers_payment_terms_id",
                schema: "sales",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "payment_due_days",
                schema: "sales",
                table: "sales_orders");

            migrationBuilder.DropColumn(
                name: "payment_terms_code",
                schema: "sales",
                table: "sales_orders");

            migrationBuilder.DropColumn(
                name: "payment_terms_id",
                schema: "sales",
                table: "customers");
        }
    }
}
