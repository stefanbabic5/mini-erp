# Architecture Decision Records

Each significant decision gets a short record: the context, the decision, the alternatives that were rejected and why, and the consequences. The decision in a record is never rewritten after it is accepted; a changed decision gets a new record that supersedes the old one. Editorial changes that leave the decision as it is (wording, typos, links) are allowed and are named in the pull request.

**Status values:** `Proposed` → `Accepted` → (`Superseded by ADR-XXXX` | `Deprecated`)

| # | Decision | Status |
|---|---|---|
| [0001](0001-modular-monolith.md) | Modular monolith, not microservices | Accepted |
| [0002](0002-postgresql-and-ef-core.md) | PostgreSQL with EF Core | Accepted |
| [0003](0003-multi-tenancy.md) | Shared database, tenant column, query filters | Accepted |
| [0004](0004-append-only-inventory-ledger.md) | Append-only inventory ledger with a balance projection | Accepted |
| [0005](0005-transactional-outbox.md) | Transactional outbox in PostgreSQL | Accepted |
| [0006](0006-keycloak-for-identity.md) | Keycloak as the identity provider | Accepted |
| [0007](0007-free-dependencies-only.md) | Free dependencies only | Accepted |
| [0008](0008-stock-reservation-concurrency.md) | Optimistic concurrency for stock reservation | Accepted |
| [0009](0009-document-numbering.md) | Gapless invoice numbers, gaps allowed elsewhere | Accepted |
| [0010](0010-docker-desktop-for-local-containers.md) | Docker Desktop for local containers (exception to ADR-0007) | Accepted |
| [0011](0011-module-contracts-projects.md) | Modules call each other through separate contracts projects | Accepted |
| [0012](0012-database-roles-and-privileges.md) | Database roles, a separate migrator and privileges granted per table | Accepted |
| [0013](0013-cross-module-transactions.md) | One database transaction across modules through a Platform component | Accepted |
| [0014](0014-shared-row-locks-for-blocked-checks.md) | A release locks the master data it checks | Accepted |
| [0015](0015-idempotency-keys.md) | Idempotency keys are saved in the transaction of the work | Accepted |
| [0016](0016-shared-transaction-for-several-writes.md) | Every operation with more than one write uses the shared transaction | Accepted |
| [0017](0017-invoice-pdf-from-an-html-layout.md) | The invoice PDF is made on request from an HTML layout | Accepted |
| [0018](0018-invoices-print-the-current-logo-and-main-bank-account.md) | Invoices are printed with the current logo and main bank account | Accepted |
| [0019](0019-outbox-messages-are-leased.md) | Outbox messages are leased, and one class reads them for every tenant | Accepted |
| [0020](0020-e-invoice-simulator.md) | The e-invoice simulator is a separate service that follows the API of SEF | Accepted |
| [0021](0021-e-invoice-submission.md) | E-invoices are submitted through the outbox, with every attempt recorded | Accepted |
| [0022](0022-items-know-that-they-were-posted.md) | An item knows that it was posted, so its unit of measure stays | Accepted |
| [0023](0023-sending-stops-while-sef-does-not-answer.md) | Sending e-invoices stops while SEF does not answer | Accepted |
| [0024](0024-buyer-decisions-are-read-once-a-day.md) | The buyers' decisions are read once a day | Accepted |
| [0025](0025-credit-memos-correct-a-posted-invoice.md) | Credit memos correct a posted invoice | Accepted |
| [0026](0026-corrections-at-sef.md) | SEF learns of a credit memo as a cancellation or as a document of its own | Accepted |
| [0027](0027-shipments-are-reversed-by-quantity.md) | Shipments are reversed by quantity, with a document of their own | Accepted |
| [0028](0028-traces-continue-through-the-outbox.md) | Traces continue through the outbox, and metrics carry no tenant | Accepted |
| [0029](0029-rate-limit-per-user.md) | The number of requests is limited per user | Accepted |
| [0030](0030-the-database-records-changes.md) | The database records who changed what | Accepted |
| [0031](0031-row-level-security.md) | The database shows a connection only the rows of its tenant | Accepted |
| [0032](0032-angular-for-the-ui.md) | The UI is built with Angular | Accepted |
| [0033](0033-login-on-the-server.md) | The login is on the server, and the browser gets only a cookie | Accepted |
| [0034](0034-the-whole-system-in-containers.md) | The whole system starts in containers with one command | Accepted |
| [0035](0035-every-login-asks-for-the-password.md) | Every login to the UI asks for the password (changes a detail of ADR-0033) | Accepted |

## Template

```markdown
# ADR-XXXX: Title

**Status:** Proposed · **Date:** YYYY-MM-DD

## Context
What forces are at play, and why a decision is needed now.

## Decision
What we will do, stated plainly.

## Alternatives considered
- **Option** — why it was rejected.

## Consequences
What becomes easier, what becomes harder, and what we must now watch for.
```
