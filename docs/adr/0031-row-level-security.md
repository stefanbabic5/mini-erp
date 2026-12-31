# ADR-0031: The database shows a connection only the rows of its tenant

**Status:** Proposed · **Date:** 2026-12-31

## Context
The tenant filter of EF Core and the write guard ([ADR-0003](0003-multi-tenancy.md)) live in the application. A raw SQL statement goes past both, and one forgotten condition would show a tenant the rows of another, the worst bug this system can have (BR-13). ADR-0003 therefore planned PostgreSQL's row-level security as a second guard, with a setting per transaction.

Since then every connection already tells PostgreSQL who its user is ([ADR-0030](0030-the-database-records-changes.md)). And some work serves every tenant: the dispatcher of the outbox ([ADR-0019](0019-outbox-messages-are-leased.md)), the clean-ups, the triggers of the audit trail and the migrations.

## Decision
- **Every table with rows of tenants has one policy**, `tenant_isolation`: a row can be read, added, changed or deleted only when its `tenant_id` is the setting `app.tenant_id` of the connection.
- **The setting belongs to the connection, not to the transaction** as ADR-0003 planned. `DatabaseSession` sets it together with the user, whenever a connection is opened in a request (the tenant of the token) or for an outbox message (the tenant of the message). Most reads run in no explicit transaction, so a setting per transaction would need one around every query. Npgsql resets the settings before the connection is used again.
- **A connection that works for no tenant gets an error, not an empty result.** Only a fault in the code can cause that, and "0 unpaid invoices" would look like a right answer.
- **A connection that could not be told its tenant and user is closed.** The next attempt opens and tells it again.
- **Work for every tenant goes through functions that run with the rights of the owner**, each for one purpose: `claim_outbox_message` leases the next message that is due and returns only that one, `delete_old_outbox_messages` deletes what was processed more than 30 days ago, and the two of ADR-0030. The application role no longer has the right to delete messages itself. The two statements of ADR-0019 that reach past the filter are now these functions; what they do is the same.
- **The owner is not bound by the policies** (no `FORCE ROW LEVEL SECURITY`): migrations correct the rows of every tenant, and the functions work with its rights. The API never connects as the owner ([ADR-0012](0012-database-roles-and-privileges.md)).
- The filter and the write guard of ADR-0003 stay. They answer 404 and name the fault in the code; the database is the second guard, not a replacement.
- **Proof:** `RowLevelSecurityTests`: queries without a tenant filter on every table the application can read, changes of another tenant's rows, a connection without a tenant, a test that finds a table without the policy, and a list of the functions that work past it.

## Alternatives considered
- **An empty result without a tenant** (`current_setting` with `missing_ok`): a harmless query by hand works too, but a background job that forgot its tenant would report nothing to do, and nobody would look for the fault.
- **A database role of its own for the dispatcher, with `BYPASSRLS`**: no functions, but a second password whose holder sees everything.
- **The outbox without a policy**: simple, and the one table where a forgotten condition would show the messages of every tenant.
- **Each tenant deletes its own old messages** after one of its messages was processed: no function past the protection, but the messages of a tenant that stopped working would stay forever.

## Consequences
- **It protects from a fault in the code, not from a stolen password.** Whoever logs in as the application role can set `app.tenant_id` to any tenant.
- Every connection to a table has to be opened through EF Core or `DatabaseSession.OpenConnectionAsync`. Any other gets an error. By hand, as `mini_erp_app`: `SET app.tenant_id = '<id>'` first.
- The settings hold for as long as the connection is in use, so the pool has to reset them: `No Reset On Close` in the connection string, or a pooler between the API and PostgreSQL that shares connections between transactions, would break this.
- An API from before this change cannot work with the migrated database: it does not say its tenant. It is stopped before the migrator runs.
- A new table needs the policy in its migration. A new column of `outbox_messages` has to be added to the result of `claim_outbox_message`.
- A new function with the rights of the owner is a new way past the protection and needs a decision.
- Raw SQL keeps its own tenant condition: the indexes begin with the tenant, and the first guard should not depend on the second.
