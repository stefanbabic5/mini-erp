using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Sales.Migrations
{
    /// <inheritdoc />
    public partial class GrantApplicationRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR-0012: the application role reads and writes rows; only the owner changes the schema.
            migrationBuilder.Sql("""
                GRANT USAGE ON SCHEMA sales TO mini_erp_app;
                GRANT SELECT, INSERT, UPDATE, DELETE ON sales.customers TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE ALL ON sales.customers FROM mini_erp_app;
                REVOKE USAGE ON SCHEMA sales FROM mini_erp_app;
                """);
        }
    }
}
