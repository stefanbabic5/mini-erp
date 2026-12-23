using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Platform.Migrations
{
    /// <inheritdoc />
    public partial class GrantApplicationRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR-0012: the application role reads and writes rows; only the owner changes the schema.
            // No DELETE on number_series: a deleted row would restart the series at 1 and hand out
            // numbers that already exist (BR-09).
            migrationBuilder.Sql("""
                GRANT USAGE ON SCHEMA platform TO mini_erp_app;
                GRANT SELECT, INSERT, UPDATE ON platform.number_series TO mini_erp_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE ALL ON platform.number_series FROM mini_erp_app;
                REVOKE USAGE ON SCHEMA platform FROM mini_erp_app;
                """);
        }
    }
}
