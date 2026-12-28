using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniErp.Inventory.Migrations
{
    /// <inheritdoc />
    public partial class MarkItemsWithLedgerEntries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Items posted before BR-28 (ADR-0022), for every tenant. Here and not in Catalog, whose migrations run
            // before this module has its tables. The lock waits for postings that have written their entries and not
            // committed yet. An older API must be stopped first (README): what it posts later marks no item.
            migrationBuilder.Sql("""
                LOCK TABLE inventory.inventory_ledger_entries IN SHARE ROW EXCLUSIVE MODE;
                UPDATE catalog.items AS item
                SET has_ledger_entries = true
                WHERE EXISTS (
                    SELECT 1
                    FROM inventory.inventory_ledger_entries AS entry
                    WHERE entry.item_id = item.id AND entry.tenant_id = item.tenant_id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing: Catalog's own migration removes the column. Roll back both or neither: when only Catalog's is
            // applied again, this one does not run and the items stay unmarked.
        }
    }
}
