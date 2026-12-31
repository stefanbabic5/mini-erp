using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class AuditTrail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                -- Every change.
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON catalog.items
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON catalog.units_of_measure
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('id', '', '', '');
                CREATE TRIGGER record_change AFTER INSERT OR UPDATE OR DELETE ON catalog.vat_exemption_reasons
                    FOR EACH ROW EXECUTE FUNCTION platform.record_change('id', '', '', '');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER record_change ON catalog.items;
                DROP TRIGGER record_change ON catalog.units_of_measure;
                DROP TRIGGER record_change ON catalog.vat_exemption_reasons;
                """);
        }
    }
}
