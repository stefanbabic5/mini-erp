# ADR-0016: Every operation with more than one write uses the shared transaction

**Status:** Proposed · **Date:** 2026-12-26

## Context
[ADR-0013](0013-cross-module-transactions.md) introduced `CrossModuleTransaction` for operations that change several modules, and says that operations inside one module do not use it, because one `SaveChanges` is already one transaction. Two later changes do not fit that rule:

- **Idempotency keys** ([ADR-0015](0015-idempotency-keys.md)): the key and the response are saved with the work, so a `POST` that changes one module also writes Platform's record.
- **Lines of a sales order:** one `SaveChanges` lets EF Core choose the order of the writes, and it writes the line before the order's row. A shipment and closing the remainder write the order's row first. Two such requests on one order could each hold the row the other waits for (a deadlock); PostgreSQL would abort one of them, and the client would get a 500. Choosing the order of the writes takes two saves, and two saves are two transactions unless something joins them.

The number of modules is therefore no longer what decides. The number of writes is.

## Decision
- An operation that saves **more than once** runs in `CrossModuleTransaction`, whether the saves are in several modules or in one. This covers every operation across modules, every `POST` that accepts an idempotency key, and every change of an order's lines.
- An operation with **one `SaveChanges`** does not use it. Today these are the `PUT`s of items, warehouses, customers, number series and the order date.
- **Lock order:** every operation on a sales order that also changes its lines, the stock or the reservations saves the order's own row first (`SalesOrder.Touch` where nothing else on the row changes yet), then the lines, then the stock. New documents with lines follow the same order.
- What an operation changes is read inside the unit of work, because the unit runs again from a fresh read after a concurrent change.
- This replaces one point of ADR-0013, "Operations that stay inside one module do not use the component". The rest of ADR-0013 stays in force: one connection, the retry, the isolation level, and nothing slow inside the unit.
- **Proof:** a test holds the order's row, sends a change or a removal of a line, and finds the line still unlocked while the request waits; another forces a shipment and a closing of one order into both orders, and the second always answers 412.

## Alternatives considered
- **Keeping the rule of ADR-0013 with exceptions in its notes**: no new record, but a reader meets the old rule first and could follow it. Turning a line change back into one `SaveChanges` looks like a simplification and would bring the deadlock back.
- **A transaction of the module's own** (`Database.BeginTransaction`) for operations inside one module: ADR-0013 would stay as it is, but there would be two mechanisms, and the retry of [ADR-0008](0008-stock-reservation-concurrency.md) would be written twice.
- **The component for every write, also a single one**: one rule without a question to ask, but more round trips to the database and more code for operations that gain nothing from it.
- **Repeating the request after a deadlock** (PostgreSQL error `40P01`): the client would not see the error, but the deadlock would still happen, after PostgreSQL's one second of waiting before it looks for one. It treats the symptom; the same lock order removes the cause.

## Consequences
- One question decides whether the component is needed: does the operation save more than once?
- Operations on one order wait for each other at the order's row, and the second answers 412.
- A line change costs one more `UPDATE` and an explicit transaction.
- The name `CrossModuleTransaction` is now narrower than its use. It is kept, because a rename would touch every operation without changing behaviour.
- A new operation that saves lines before their document would bring the deadlock back. The compiler does not see this; the test above covers changing and removing a line, and a new operation needs its own.
