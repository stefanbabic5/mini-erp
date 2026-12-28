# ADR-0022: An item knows that it was posted, so its unit of measure stays

**Status:** Accepted · **Date:** 2026-12-28

## Context
The inventory ledger holds quantities without a unit; the unit is on the item. If an item with a receipt of 100 pieces is changed to kilograms, the same entry says 100 kg. The unit therefore has to stay once an item has ledger entries (BR-28).

The item belongs to Catalog and the entries to Inventory. Inventory already asks Catalog for items ([ADR-0011](0011-module-contracts-projects.md)); Catalog knows nothing of Inventory.

## Decision
- The unit is fixed by the **first ledger entry**, not by the current stock. An item without a unit (from before units existed) can still get one.
- **Inventory tells Catalog** when it posts items (`ICatalogItems.FixUnitsOfMeasureAsync`), in the transaction of the posting ([ADR-0013](0013-cross-module-transactions.md)). Catalog keeps it in `Item.HasLedgerEntries`, which never goes back to false. Receipts and adjustments do it; a shipment need not, because stock comes only from those two.
- The flag changes the item's row, so a change of the item that was read before the first posting answers `412`, and a posting waits for a change in progress. No further lock is needed.
- Items are updated and locked in the order of their ids, by a release too ([ADR-0014](0014-shared-row-locks-for-blocked-checks.md)), so that postings and releases of the same items may wait but never deadlock.
- **A release refuses an order line whose unit is not the item's any more.** Until the first posting the unit can change while a draft already has the old one.

## Alternatives considered
- **Catalog asks Inventory at every change of the unit**: the fact stays in one place, but the two modules would depend on each other, and a posting would have to lock the item to keep the answer true until the change commits.
- **Fixed only while there is stock**: a wrong unit could be corrected by adjusting the stock to zero, but the ledger would then hold entries in two units with nothing to tell them apart.
- **The unit on every ledger entry**, as in Business Central: the history would stay readable after a change, but every quantity, balance and reservation would have to be read together with a unit. This can still be added later.
- **Refusing the change while an open order has the item**: the user would see it earlier, but Catalog would have to ask Sales, and one forgotten draft would block the change.

## Consequences
- A wrong unit found after the first posting means a new item.
- The first posting of an item changes its `ETag`.
- A receipt or an adjustment names no unit. If the unit changes while the first posting is being entered, or while it waits for that change, the quantity counts in the new unit, which is then fixed.
- The same fact is in two modules. They cannot differ as long as every new kind of posting that can be an item's first one calls the contract.
- A migration of Inventory sets the flag of items that were posted before, so it writes once to a table of Catalog. The older API must be stopped before it runs, and the two migrations are rolled back together.
