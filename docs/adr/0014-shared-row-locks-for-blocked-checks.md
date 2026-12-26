# ADR-0014: A release locks the master data it checks

**Status:** Accepted · **Date:** 2026-12-25

## Context
A release is refused when the order's customer or an item on it is blocked (BR-11), or its warehouse is (BR-17). The three rows belong to three modules and are only read. The `xmin` check of [ADR-0008](0008-stock-reservation-concurrency.md) protects rows a transaction changes, not rows it only reads. So a block saved between the check and the commit goes unnoticed: the block is confirmed first, and the order is released after it.

[ADR-0013](0013-cross-module-transactions.md) gives the release one transaction across the modules, so a lock taken in any of them can last until the commit.

## Decision
- A release reads the customer, the warehouse and the items inside its transaction with `SELECT ... FOR SHARE`, and checks the blocked flags on those rows. The locks last until the transaction ends.
- `FOR SHARE`, not `FOR UPDATE`: releases that share a customer, an item or a warehouse do not wait for each other. A change of such a row (a block, an unblock, a `PUT`) waits for the release, and a release waits for a change that has not committed yet and then sees its result.
- Contracts offer the lock as a separate method (`FindAndLockAsync` on `ICatalogItems` and `IInventoryWarehouses`), which throws outside a cross-module transaction. `FindAsync` stays without a lock.
- EF Core cannot express a row lock, so these reads are raw SQL ([ADR-0002](0002-postgresql-and-ef-core.md) allows it for such statements). Each statement names the tenant itself ([ADR-0003](0003-multi-tenancy.md)).
- Stock balances keep the optimistic check of ADR-0008. Creating an order, adding a line and posting a receipt still read the flags without a lock: a draft is checked again when it is released, and a receipt records goods that have already arrived.
- **Proof:** tests that hold one transaction open and check, for each of the three, that a release waits for a block in progress and then refuses, that a block waits for a release in progress, and that a release does not wait for another release's locks.

## Alternatives considered
- **Reading the flags before the transaction, without a lock**: less code, no waiting and no raw SQL. The data would end up the same as if the release had come just before the block. Rejected because a release could then be committed after the block was already confirmed to the user who set it.
- **`SERIALIZABLE` isolation**: PostgreSQL would look for conflicts by itself, but it allows this very case, because the result equals the order "release, then block". It would also add serialization failures to every cross-module operation.

## Consequences
- After a block is confirmed, no release that ignored it can still be committed.
- A block or an edit of an item, customer or warehouse can wait for the releases that use it. Units of work must stay short, as ADR-0013 already asks. A steady stream of releases of one item could keep a block waiting; this is not measured.
- The read contracts have two methods, and the caller must pick the right one.
- `FOR SHARE` needs the `UPDATE` privilege on the table, which the application role has on all three ([ADR-0012](0012-database-roles-and-privileges.md)).

## Notes
- **2026-12-26:** posting a shipment uses the same lock, for the customer only: a blocked customer stops a shipment (BR-11), a blocked item or warehouse does not (BR-17). The decision above is unchanged.
