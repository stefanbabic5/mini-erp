# ADR-0013: One database transaction across modules through a Platform component

**Status:** Accepted · **Date:** 2026-12-25

## Context
Releasing a sales order changes two modules: Sales sets the order's status, Inventory adds reservations and raises `Reserved` on the balances (BR-02). If only one of them is saved, stock is reserved for an order that is still a draft, or an order is released without its stock. Reopening and cancelling a released order, posting a shipment and closing a remainder have the same shape.

[ADR-0001](0001-modular-monolith.md) decides that such operations share one database transaction, but not how. Each module has its own `DbContext`, and each `DbContext` takes its own connection from the pool. A PostgreSQL transaction belongs to one connection, so two contexts do not share a transaction by themselves.

[ADR-0008](0008-stock-reservation-concurrency.md) adds a second requirement: on a concurrency conflict the whole unit of work is repeated from a fresh read, which here includes the changes of both modules.

## Decision
- A component in `MiniErp.Platform` runs a unit of work across modules. It opens one connection and one local PostgreSQL transaction and makes the participating `DbContext`s use them. It commits when the unit of work succeeds and rolls back when the unit refuses or throws.
- The module that owns the operation starts it (Sales for a release). It calls the other module through its contract ([ADR-0011](0011-module-contracts-projects.md)). Contracts carry no connection, transaction or `DbContext`.
- The component also owns the retry of ADR-0008. On a concurrency conflict it rolls back, clears the change trackers of all participants, and runs the whole unit again in a new transaction, up to a fixed number of attempts.
- The isolation level stays PostgreSQL's default, `READ COMMITTED`. Lost updates are prevented by the `xmin` check of ADR-0008, not by the isolation level.
- Nothing slow or external runs inside the unit of work: no HTTP calls, and document numbers that may have gaps are taken before it ([ADR-0009](0009-document-numbering.md)).
- Operations that stay inside one module do not use the component; one `SaveChanges` is already one transaction.
- Every operation that uses it is listed in `CLAUDE.md`, as ADR-0001 requires.
- **Proof:** a test in which the second module's write fails and neither module's change is kept, and the parallel release test of ADR-0008.

## Alternatives considered
- **`TransactionScope`**: the least code, because connections opened inside the scope enlist by themselves. Which connections take part is not visible in the code, and two connections open at the same time need a distributed transaction, which is more machinery than one database justifies. The retry would still have to be written.
- **Passing the transaction through the contract** (`ReserveAsync(..., DbTransaction)`): no new component, and the signature shows who takes part. Contracts would then depend on the database, which makes a later split of a module harder, and every calling module would have to write the transaction and the retry itself. It would be the better choice if only one operation ever crossed modules.

## Consequences
- Release, reopen, cancel, shipment and closing a remainder use the same tested mechanism.
- Platform gets a component that every cross-module operation depends on; a mistake in it affects all of them, so it needs its own tests.
- A contract's signature does not show that the call must run inside a shared transaction. The contract's documentation says so, and the implementation refuses to run outside one.
- The transaction holds row locks from the first write or locking read to the commit, so units of work must stay short.
- Splitting a module into its own service would still need a saga for these operations, as ADR-0001 says.

## Notes
- **2026-12-26:** [ADR-0015](0015-idempotency-keys.md) changes one point: a `POST` that accepts an idempotency key uses the component even when only one module writes, because the key is saved in the same transaction. The rest of the decision is unchanged.
- **2026-12-26:** changing and removing a sales order line use the component too, although only Sales writes. They need two saves in one transaction, the order's row before the line, so that they take locks in the same order as a shipment and cannot deadlock with it. One `SaveChanges` writes the line first.
