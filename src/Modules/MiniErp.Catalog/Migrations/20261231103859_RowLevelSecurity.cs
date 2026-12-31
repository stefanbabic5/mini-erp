using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class RowLevelSecurity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                -- ADR-0031. The connection says for which tenant it works (DatabaseSession). One that does not gets an error.
                -- The owner is not bound by the policies: migrations and the functions of ADR-0030 and ADR-0031 work for every tenant.
                ALTER TABLE catalog.units_of_measure ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON catalog.units_of_measure
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE catalog.vat_exemption_reasons ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON catalog.vat_exemption_reasons
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                ALTER TABLE catalog.items ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_isolation ON catalog.items
                    USING (tenant_id = current_setting('app.tenant_id')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP POLICY tenant_isolation ON catalog.units_of_measure;
                ALTER TABLE catalog.units_of_measure DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON catalog.vat_exemption_reasons;
                ALTER TABLE catalog.vat_exemption_reasons DISABLE ROW LEVEL SECURITY;
                DROP POLICY tenant_isolation ON catalog.items;
                ALTER TABLE catalog.items DISABLE ROW LEVEL SECURITY;
                """);
        }
    }
}
