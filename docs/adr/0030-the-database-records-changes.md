# ADR-0030: The database records who changed what

**Status:** Accepted · **Date:** 2026-12-31

## Context
When a price is wrong, somebody has to be able to see who changed it, when, and from what (BR-36). Most such changes are honest mistakes, and Finance has to find them without asking an Admin. The rows themselves keep only their current values.

Two places could write this down: the application, when it saves, or the database, when a row changes. The application does not see everything. Some of its own changes are single `UPDATE` statements that load no entity, and somebody with a login to the database can change a row without the application.

## Decision
- **Triggers write the trail.** Every table of a tenant, except the outbox, the idempotency keys and the trail itself, has the trigger `record_change`, which calls one function, `platform.record_change()`. The entry holds the time, the user, the table, the key of the row, and the old and the new value of every changed column. It is written in the transaction of the change, so both exist or neither does.
- **The API says for whom a connection works.** `DatabaseSession` sets `app.origin`, `app.user_id` and `app.user_name` whenever a connection is opened in a request or for an outbox message. Npgsql resets them when the connection goes back to the pool. A change without them is recorded with the origin `Database` and the login of the connection.
- **Two kinds of tables.** Master data, settings and sales orders with their lines: every change. Posted documents, the ledger, balances, reservations and the submissions of e-invoices: only a change past the application, because their own documents say who caused a change by the application: who posted, who changed the status of the order, who asked for an e-invoice to be sent or settled a credit memo. What the buyer decided is read from SEF and is the work of no user. One exception: who restarted a failed outbox message is not recorded anywhere.
- **Not recorded:** the content of secrets and pictures (only that they changed), and, when the application makes the change, `created_at`, `updated_at` and the counter of a number series.
- **The application cannot change the trail.** Its role may only read entries. The functions run with the rights of the owner.
- **Settings per tenant** (BR-37): on or off, and how long entries are kept, 12 months unless changed and never less than 6. A change of the settings is always recorded. A function in the database deletes old entries, for the API once an hour and in parts, so that a large clean-up does not run into a timeout; it never deletes a younger one.
- **Proof:** `AuditTrailTests`, with changes made through the API and past it, and a test that finds a table without a trigger.

## Alternatives considered
- **An interceptor in EF Core**, like the one that guards the tenant: everything stays in C# and a new table needs nothing. It sees only what is saved through loaded entities, so a changed price in the database itself would leave no trace. It is close to how Business Central works, where the server records changes and direct SQL is invisible.
- **Temporal tables or logical decoding**: they keep the old values, but not the user, and need more to run.
- **The right to delete for the application**: no second function, but a fault or a stolen password of the API could remove a fresh trace.
- **Master data only, not orders**: about 8 entries less for every order, but nobody could see who changed the quantity of a line before it was shipped.

## Consequences
- **It records, it does not warn.** Somebody has to read the trail.
- **It is no protection from the owner of the database**, who can disable a trigger, empty a table with `TRUNCATE`, or change the entries. Somebody with the password of the application role cannot do that, but can pretend: a connection that sets `app.user_name` is recorded under that name, and one that sets `app.origin` changes balances without an entry. They can switch the trail off too, which leaves an entry.
- Every connection that writes has to be opened through EF Core or `DatabaseSession.OpenConnectionAsync`. Otherwise its changes look as if they were made past the application.
- Every opened connection costs one more short command.
- An order that is created, released, shipped and invoiced leaves about 8 entries, about 800 bytes each with the indexes.
- A new table needs a trigger in its migration, and a new secret column has to be named there, or its content is recorded.
- The triggers of the modules call a function of Platform, so Platform is migrated first. The migrator does that.
- Values are stored under the names of the columns, as they were at that time.
