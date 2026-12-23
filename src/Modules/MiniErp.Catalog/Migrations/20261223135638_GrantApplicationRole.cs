using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class GrantApplicationRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR-0012: the application role reads and writes rows; only the owner changes the schema.
            // DELETE is granted because an item without ledger entries may be deleted (BR-12).
            migrationBuilder.Sql("""
                GRANT USAGE ON SCHEMA catalog TO mini_erp_app;
                GRANT SELECT, INSERT, UPDATE, DELETE ON catalog.items TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE ALL ON catalog.items FROM mini_erp_app;
                REVOKE USAGE ON SCHEMA catalog FROM mini_erp_app;
                """);
        }
    }
}
