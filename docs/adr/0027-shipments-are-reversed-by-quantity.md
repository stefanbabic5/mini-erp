# ADR-0027: Shipments are reversed by quantity, with a document of their own

**Status:** Proposed · **Date:** 2026-12-30

## Context
A posted shipment never changes (BR-06), and a credit memo moves no goods ([ADR-0025](0025-credit-memos-correct-a-posted-invoice.md)). When goods come back, or a shipment was posted by mistake, the stock and the order have to follow. The ledger has had an entry type for it from the start ([ADR-0004](0004-append-only-inventory-ledger.md)).

Two things make it more than the opposite of a shipment. The order may still wait for the goods, or not. And the goods may be on an invoice, which only Invoicing knows by shipment: Sales keeps one invoiced quantity for the whole order line.

## Decision
- **A reversal belongs to one shipment and lists what came back of its lines**, any quantity up to what the shipment took out, over all of its reversals (BR-35). It says why, has its own number (`SHIPR`, gaps allowed) and is posted by the warehouse. How much came back is added up from the reversals, because the shipment's lines cannot change.
- **The order decides where the goods go.** While its remainder is open, they are outstanding again and reserved for the order in the same transaction. Once the remainder was closed (BR-16), nobody waits for them: the quantity is closed too, and the stock is available to everyone. That is asked of the whole order, not of the line.
- **The status follows what is still delivered.** Nothing any more: `Released` when the goods are awaited again, so the order can be cancelled or reopened, and `Cancelled` when the remainder was closed. Otherwise `PartiallyShipped`, or `Shipped` or `Invoiced` after a closed remainder.
- **What an invoice charges of that shipment needs a credit memo first** (BR-05). Sales asks Invoicing through `IInvoicedShipments`, in the same transaction and after the order's row is locked, so no invoice can take the goods in between. This is the first contract that Invoicing offers ([ADR-0011](0011-module-contracts-projects.md)). A posted credit memo is enough; SEF does not have to have it yet, because the goods are back whatever SEF says.
- **An invoice charges only what did not come back**: Sales gives Invoicing every shipment less its reversals, and how much came back. While SEF does not have the correction of an invoice that charges returned goods, the same quantity of whatever was shipped instead of them waits (BR-34); otherwise two valid invoices would stand there for one delivery.
- **Nothing blocked stops it**: not the customer, the item or the warehouse (BR-11, BR-17). The goods are there, and the ledger has to say so.
- **An order line that was shipped stays on the order**, also when the order is a draft again: the posted shipment names it. Its quantity and price can be changed.

## Alternatives considered
- **Only whole lines, as Undo Shipment in Business Central**: no sum to keep, but there a part comes back with another document, the Sales Return Order, which does not exist here. 3 of 6 pieces could not return to the stock.
- **The returned quantity always waits for a new shipment**: one rule, but it would reopen an order whose remainder a person had closed for good.
- **The returned quantity is always available**: simpler for the stock, but after a wrong shipment another order could take the goods before the right one is posted.
- **Compare only the order line's shipped and invoiced quantities**: no question to Invoicing, but with two shipments the one that is on the invoice could be reversed while the other is not invoiced, and the posted invoice would charge goods that are back.
- **Sales keeps the invoiced quantity for every shipment**: no call either, but the same fact would be in two modules.
- **Invoicing refuses through an interface that Sales defines**: the reference would point one way only, but it would be an exception to how every other module offers what it knows.

## Consequences
- Sales and Invoicing now use each other's contracts. The projects have no cycle, but neither module can be split out without a remote call to the other.
- A credit memo takes its quantity from the newest shipments of the invoice line, and only from those can the goods come back. When the pieces that returned left with an older shipment, the reversal is posted for the one that the credit memo names; the item and the warehouse are the same.
- When the buyer rejects a credit note after the goods came back, the invoice still charges them at SEF. A person settles it (BR-34).
- When that rejection comes after the replacement was invoiced too, goods shipped later wait until the case is settled, although they are on no invoice. To let them through, it would have to be stored which invoice came after which credit memo. The wait ends with a confirmation that finance has to give anyway.
- A reversal cannot be reversed. The goods are shipped again instead.
