# ADR-0012: Database roles, a separate migrator and privileges granted per table

**Status:** Proposed · **Date:** 2026-12-23

## Context
[ADR-0004](0004-append-only-inventory-ledger.md) decides that the database enforces the append-only ledger (BR-01): the application's role has no `UPDATE` or `DELETE` on the ledger table, and migrations run under a separate owner role. It leaves open how. Until now the API logged in as the database owner (in the Docker image, a superuser) and applied migrations itself at start-up, so it could change or drop anything.

BR-06 already says posted shipments, invoices and credit memos are immutable. Posted stock receipts exist since phase 2 and are immutable in the same way, but the rule did not name them and nothing outside the code protected them.

Three questions had to be answered: how the API gets a connection with fewer rights than the owner, where the role and its privileges are defined, and which tables the database protects.

## Decision
- **Two roles.** The owner (`POSTGRES_USER`, `mini_erp` locally) owns every schema and table and is used only to migrate. The API logs in as **`mini_erp_app`**: `LOGIN`, no superuser, no `CREATEDB`, no `CREATEROLE`, no `BYPASSRLS`, and no privilege to create or change objects.
- **A separate migrator.** `src/MiniErp.Migrator` is a small console program that registers every module's `DbContext` on the owner's connection (`ConnectionStrings:MiniErpMigrations`) and applies their migrations. The API has only the application role's connection (`ConnectionStrings:MiniErp`) and never migrates, so the API process never holds the owner's password. The integration tests call the same migrator code before they start the API.
- **The role comes from an init script**, `deploy/postgres/init/01-application-role.sql`. `compose.yaml` mounts it into the PostgreSQL image's `/docker-entrypoint-initdb.d`, and the tests copy the same file into their Testcontainers database. Its password comes from `MINI_ERP_APP_PASSWORD`.
- **Privileges are granted explicitly, table by table, in migrations.** The migration that creates a table also grants the application role exactly what the code needs on it, and `USAGE` on the module's schema. There are no default privileges: a new table without a grant is closed, and the test that lists every table's privileges fails until its migration decides.
- **What the database protects:**

  | Kind of table | Application role | Why |
  |---|---|---|
  | Ledger (`inventory_ledger_entries`) and every posted document with its lines (`posted_receipts`, `posted_receipt_lines`; later shipments, invoices, credit memos, adjustments) | `SELECT, INSERT` | BR-01 and BR-06: corrections are new documents and entries, never edits |
  | Balance projection (`inventory_balances`) | `SELECT, INSERT, UPDATE` | a deleted balance row would break `SUM(ledger) = OnHand` (ADR-0004) |
  | Number series (`number_series`) | `SELECT, INSERT, UPDATE` | a deleted row restarts the series at 1 and hands out numbers that exist (BR-09) |
  | Master data (`items`, `customers`, `warehouses`) | `SELECT, INSERT, UPDATE, DELETE` | BR-12 allows deleting an item or warehouse that has no ledger entries |
  | Migrations history (`__ef_migrations_history` in each schema) | nothing | only the migrator reads it |

- A posted document that needs an administrative field changed after posting (for example an e-invoice status) gets an `UPDATE` grant on **that column only**, in the migration that adds it. The posted content (numbers, dates, quantities, amounts) is never granted `UPDATE`.

## Alternatives considered
- **One login, then `SET ROLE mini_erp_app` on every connection**: one connection string and one password, but any SQL the application sends can run `RESET ROLE` and get the owner's rights back. It protects against a bug, not against SQL injection.
- **Two connection strings in the API** (the application's for requests, the owner's for migrations at start-up): development stays as it was, but the API process holds the owner's password whenever it migrates, and the protection depends on leaving that setting out outside development.
- **Roles and privileges in C# at start-up** (create the role if missing, grant on every table, revoke on the ledger): works on an existing volume without recreating it, but the privileges live in code that runs on every start rather than in the migrations that create the tables, and the owner must be allowed to create roles.
- **Init script with `ALTER DEFAULT PRIVILEGES`** (every new table automatically writable, `REVOKE` only for the ledger): least code, but it fails open: a new append-only table is fully writable unless someone remembers the `REVOKE`.
- **Only the ledger protected** (exactly what ADR-0004 says): posted documents would be protected only by the code not changing them, although BR-06 calls them immutable.
- **Migrating with `dotnet ef database update` per context, or EF migration bundles**: no new project, or the standard deployment artifact, but the tests would apply migrations through other code than developers and deployment do.

## Consequences
- Neither a bug, nor hand-written SQL, nor an attacker who gets SQL through the API can change or delete a ledger entry or a posted document: PostgreSQL answers `permission denied` (`42501`). `DatabasePrivilegeTests` proves it, and lists the application role's privileges on every schema and every table except PostgreSQL's own, so a new schema or table fails it until it is listed.
- Every migration that creates a table must grant on it. Forgetting fails the tests at once instead of opening a hole.
- The role name `mini_erp_app` is fixed in migrations.
- A fresh clone runs one more command before the API: `dotnet run --project src/MiniErp.Migrator`. An existing local volume must be recreated once (`docker compose down -v`), because the init script runs only on an empty data directory.
- The Docker image makes the owner a superuser. That is acceptable for the role that only migrates in development; a real deployment would use a non-superuser owner.
- `PostedInvoice.EInvoiceStatus` (specification §4.4) changes after posting; phase 3 either keeps that status only in `EInvoiceSubmission` or grants `UPDATE` on that column alone.
