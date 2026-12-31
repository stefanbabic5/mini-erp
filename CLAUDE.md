# CLAUDE.md

Guidance for Claude Code sessions in this repository.

## What this is

**mini-erp** is a multi-tenant ERP backend on .NET: catalog → inventory → sales orders → shipments → invoices → e-invoice submission. It is a **personal project** that rebuilds from scratch how an ERP such as Microsoft Dynamics 365 Business Central posts documents, to get the hard parts of backend development right: concurrency, transactional integrity, isolation between companies (tenants), and resilience to an unreliable external system. It is not a product: scope decisions favour depth in those areas over breadth of features.

- Specification (scope, domain model, business rules `BR-xx`, phases): [docs/specification.md](docs/specification.md)
- Architecture decisions: [docs/adr/](docs/adr/README.md)
- Rules for every screen of the UI: [docs/ui-guidelines.md](docs/ui-guidelines.md)

**Status (2026-12-31):** phase 1 complete (specification §8): foundation, auth, tenancy, number series, Catalog items, Sales customers; skill library added. Phase 2 complete (inventory and sales orders): warehouses, stock receipts, stock adjustments, warehouse blocking (BR-17), sales orders with lines and stored amounts, their release with stock reservation, reopen, cancel, partial shipments and closing the remainder, a cursor-paged order list, the inventory ledger and the database roles that make the ledger and posted documents append-only, and idempotency keys on every state-changing `POST`. Phase 3 complete (invoicing and e-invoicing): company information, the issuer of the invoices, the gapless number series that starts again every year, posting invoices for what was shipped of an order, and the invoice PDF in the customer's language and with the company's logo and main bank account, payment terms with the due date of an invoice, the reasons for a VAT exemption with their official category, units of measure, which are fixed once an item was posted, the outbox with its dispatcher, the e-invoice simulator, and the submission of posted invoices to it, with a circuit breaker for an outage, and the daily reading of what the buyers decided, with the acceptance test of the phase, and credit memos with their PDF, which are sent to SEF as a cancellation or a credit note, and shipment reversals. Phase 4 (production readiness and a client) in progress: its steps, their order and its acceptance criteria are in specification §8. Built: the tenant and the user in the logs, traces through the outbox and the simulator, metrics of released orders and of the submission of documents, the load test with the limit on database connections, the rate limit per user, the audit trail, row-level security, the second run of the load test, the demo data, the unit tests of the domain, the login of the UI on the server (`MiniErp.Web`), and the whole system in containers; next is the UI itself. ADRs 0001–0035 are `Accepted`. Public repository: https://github.com/stefanbabic5/mini-erp. Work lands through pull requests, squash-merged into `main` (the repository allows only squash merges since 2026-11-15; PRs #1–#10 went in as merge commits).

## Working agreements

### 1. Free dependencies only ([ADR-0007](docs/adr/0007-free-dependencies-only.md))
- Only OSI-licensed libraries (MIT, Apache 2.0, BSD, PostgreSQL) or free tiers that need no payment and no card.
- **Never add:** MediatR, AutoMapper, MassTransit v9+, FluentAssertions v8+, NServiceBus, or any paid cloud service.
- Every new package, container image or tool gets a licence check before it is added (also before a major version bump), a row in the PR description's package table, and its licence written next to it: a comment in `Directory.Packages.props` for a package, a comment in `compose.yaml` or the `Dockerfile` for an image, and in parentheses on the `dotnet-tools.json` line of "Repository layout" below for a local tool (`dotnet-tools.json` cannot hold comments).
- Cloud-specific services only behind an interface with a local implementation that runs in Docker.

### 2. Decisions are written down
- Any significant decision (a pattern, a data-shape choice, a trade-off) gets an ADR using the template in [docs/adr/README.md](docs/adr/README.md), with the rejected alternatives and why.
- A new dependency gets an ADR only when it changes the architecture (as EF Core or Keycloak did) or is an exception to ADR-0007 (as ADR-0010 is). Otherwise the licence check in working agreement 1 is enough.
- The decision of an `Accepted` ADR is never rewritten; a changed decision gets a new ADR that supersedes it. Editorial changes that leave the decision as it is (wording, typos, links) are allowed and are named in the PR.
- The specification is a living document: when behaviour changes, update it in the same change.

### 3. Business rules are traceable
- Every rule in specification §6 has an id (`BR-01`…). Tests that prove a rule carry its id in their name, e.g. `BR02_parallel_releases_never_make_available_negative`.
- A new rule gets a new id; ids are never reused.

### 4. Evidence over claims
- Never say something works without running it. Report test results as they are.
- Integration tests run against real PostgreSQL (Testcontainers). Do not mock the database.
- Concurrency rules (BR-02, BR-09) are proven with parallel tests, not by reasoning alone.
- The README, the specification and every other document may only claim what a test, a measurement or the code proves; something decided but not built is labelled as such.

### 5. Git
- Never commit to `main`. Work on branches: `feature/`, `fix/`, `docs/`, `test/`, `chore/`.
- Never commit, push or create a remote without the maintainer's explicit go-ahead in the conversation.
- Commit messages, PR descriptions, code and documents contain no AI attribution: no Co-Authored-By trailers, no 'Generated with' footers, no 'assisted by' tags.
- Before a pull request is opened, the change gets a code review by the `mini-erp-reviewer` agent (`.claude/agents/`), started by the authoring session without asking. It has its own context and does not see the authoring conversation, so the reviewer has no stake in the change. Every finding is fixed or answered in the PR; a fix that adds or changes behaviour is reviewed again (`mini-erp-change-control` §4).
- Pull requests are squash-merged by the maintainer; the squash commit takes the PR's title and description, and GitHub deletes the branch after the merge.

### 6. Language
- Everything in the repository is in **English**: code, comments, docs, commit messages.

### 7. Code and design style
- Prefer explicit, readable code over clever or magic code: every line should be easy to explain in a review.
- When there is a real design choice, lay out the options and their consequences for the maintainer to decide, instead of choosing silently.
- The domain is modelled on Business Central; the Business Central equivalent of each concept is in specification §3.

## Architecture in one screen

- **Modular monolith** ([ADR-0001](docs/adr/0001-modular-monolith.md)): modules Catalog, Inventory, Sales, Invoicing, plus Platform. Each module owns its own PostgreSQL schema and `DbContext`, and exposes a small public contract. Modules never reference each other's internals; architecture tests enforce this.
- **PostgreSQL + EF Core** ([ADR-0002](docs/adr/0002-postgresql-and-ef-core.md)), `xmin` as the concurrency token.
- **Multi-tenancy** ([ADR-0003](docs/adr/0003-multi-tenancy.md)): in a request the tenant comes only from the token's `tenant_id` claim (in the background, from the outbox message); global query filters; another tenant's id answers `404`. Every module DbContext derives from `ModuleDbContext` (own schema, own migrations history, a tenant query filter on every `ITenantOwned` entity) and is registered with `AddModuleDbContext<T>()`, which adds `TenantSaveChangesInterceptor` (stamps the tenant on inserts, throws `CrossTenantWriteException` on writes to another tenant's rows). Raw SQL bypasses the filter and must filter by tenant itself.
- **Row-level security** ([ADR-0031](docs/adr/0031-row-level-security.md)): the second guard. `Platform/Database/DatabaseSession` tells every opened connection its tenant, and the policy `tenant_isolation` on every table shows and changes only the rows of that tenant; a connection without one gets an error. **Every migration that creates a table adds the policy.** Work for every tenant goes through functions with the rights of the owner (`platform.claim_outbox_message`, `platform.delete_old_outbox_messages` and those of the audit trail); a new one needs a decision.
- **Number series** (`src/MiniErp.Platform/Numbering/`): `INumberSeriesService.NextAsync(code)` is one atomic upsert in its own short transaction (gaps allowed, never duplicates). `IGaplessNumberSeries.NextAsync(code, documentDate)` is for invoices and credit memos ([ADR-0009](docs/adr/0009-document-numbering.md)): the same kind of upsert inside the posting's `CrossModuleTransaction`, one counter per year, so a rolled-back posting gives its number back and postings of one tenant wait for each other.
- **Module contracts** ([ADR-0011](docs/adr/0011-module-contracts-projects.md)): a module offers interfaces in a separate `MiniErp.<Name>.Contracts` project, implements them internally and registers them in DI; callers reference only that project. Calls run in the caller's scope, so the tenant filter applies.
- **Inventory ledger** ([ADR-0004](docs/adr/0004-append-only-inventory-ledger.md)): stock receipts and adjustments write ledger entries and the balance projection in one transaction; a negative adjustment that would take more than is available is refused (BR-03), by the code and by a check constraint on `inventory_balances`; a posting tells Catalog in the same transaction that the items were posted, which fixes their unit of measure (`FixUnitsOfMeasureAsync`, BR-28, [ADR-0022](docs/adr/0022-items-know-that-they-were-posted.md)); every command inside Inventory that writes balances goes through `StockWriteRetry` (whole unit of work retried from a fresh read, [ADR-0008](docs/adr/0008-stock-reservation-concurrency.md)).
- **Transactions across modules** ([ADR-0013](docs/adr/0013-cross-module-transactions.md)): `Platform/Database/CrossModuleTransaction` runs a unit of work of several modules in one database transaction, with the same retry; every module that writes joins it with its own DbContext, also behind a contract. Operations that use it: releasing a sales order (Sales sets the status, Inventory reserves the stock through `IStockReservations`, BR-02), reopening and cancelling one or closing its remainder (Inventory removes the reservations), posting a shipment (Sales writes the posted shipment and the shipped quantities, Inventory the ledger entries, balances and reservations through `IStockShipments`), reversing one (the same two; Invoicing says through `IInvoicedShipments` what is invoiced of it), posting an invoice (Invoicing leads and writes the invoice; Sales records the invoiced quantities and the order's status through `ISalesOrderInvoicing`, Platform gives the seller through `IOwnCompany` and the number), and posting a credit memo (the same three; Sales takes the invoiced quantities back). Every other `POST` uses it too, because the idempotency key is saved with the work (ADR-0015): creating, blocking and unblocking items, warehouses and customers, creating payment terms, bank accounts, units of measure and VAT exemption reasons, making a bank account the main one, restarting an outbox message, starting the submission of an e-invoice, confirming that SEF does not have one, checking its status, settling a credit memo, creating an order, adding a line, and posting a stock receipt or adjustment (these two through `StockWriteRetry`). Changing and removing an order line use it to save the order's row before the line, the same order as in every other operation on an order. The rule ([ADR-0016](docs/adr/0016-shared-transaction-for-several-writes.md)): an operation that saves more than once uses it, one with a single `SaveChanges` does not. A release also locks the customer, warehouse and items it checks (`FindAndLockAsync`, `SELECT ... FOR SHARE`), so none can be blocked before it commits; a shipment locks only the customer ([ADR-0014](docs/adr/0014-shared-row-locks-for-blocked-checks.md)).
- **Idempotency keys** ([ADR-0015](docs/adr/0015-idempotency-keys.md), BR-14; `src/MiniErp.Platform/Idempotency/`): every state-changing `POST` is marked `.AcceptsIdempotencyKey()`, does its writes in `CrossModuleTransaction`, reads what it changes inside it, and ends the unit of work with `IdempotentResponse.StoreAsync`, so the key, the response and the work are committed together. Only successful responses are stored.
- **Keycloak** ([ADR-0006](docs/adr/0006-keycloak-for-identity.md)) as OIDC provider; tests sign their own tokens (`tests/MiniErp.IntegrationTests/TestTokens.cs`).
- **Security** (`src/MiniErp.Platform/Security/`): endpoints require a *permission* (`Permissions`, used as the policy name), never a role; `RolePermissions` is the only role → permission matrix (specification §2). A fallback policy makes every endpoint require an authenticated user with a valid `tenant_id` unless it calls `AllowAnonymous()`. Code gets the tenant from `ITenantContext`, never from the request.
- **Invoice PDF** ([ADR-0017](docs/adr/0017-invoice-pdf-from-an-html-layout.md), `src/Modules/MiniErp.Invoicing/Invoices/Pdf/`): made on every request from the posted invoice and never stored. `InvoiceLayout.html` (Liquid) says where things stand, `InvoicePdfModel` gives it finished texts, `InvoicePdfLabels` holds the fixed texts and the number and date formats of each language (`Platform/Printing/DocumentLanguages`), and `Platform/Printing/HtmlToPdf` makes the PDF without access to files or the network. After a change of the layout or of PeachPDF, look at a printed invoice: the tests check only the text and the size of the logo. The logo and the bank account are the company's current ones (`IOwnCompany.FindLogoAsync`, `FindMainBankAccountAsync`), not copies on the invoice ([ADR-0018](docs/adr/0018-invoices-print-the-current-logo-and-main-bank-account.md)).
- **Database roles** ([ADR-0012](docs/adr/0012-database-roles-and-privileges.md)): the API connects as `mini_erp_app` (created by `deploy/postgres/init/`), which may not change the schema and may only read and insert the ledger and posted documents (BR-01, BR-06). `src/MiniErp.Migrator` applies the migrations as the owner; the API never migrates. **Every migration that creates a table grants the application role exactly what the code needs on it** (see the `GrantApplicationRole` migrations) and adds the table to `DatabasePrivilegeTests`.
- **Transactional outbox** ([ADR-0005](docs/adr/0005-transactional-outbox.md), [ADR-0019](docs/adr/0019-outbox-messages-are-leased.md), BR-24; `src/MiniErp.Platform/Outbox/`): `IOutbox.AddAsync` saves a message inside the `CrossModuleTransaction` of the work. `OutboxDispatcher`, a `BackgroundService` in the API, leases one message after another and runs its `IOutboxHandler` with no transaction open and with the message's tenant as the current one (`MessageTenant`). At-least-once delivery: handlers are idempotent and obey their cancellation token. `OutboxProcessor` is the only class that may use `IgnoreQueryFilters()`.
- **Telemetry** ([ADR-0028](docs/adr/0028-traces-continue-through-the-outbox.md)): an outbox message keeps the span that left it, and every attempt continues that trace, except work planned for later, which begins its own. `Platform/Security/RequestIdentity` puts the tenant and the user on the logs and the span of a request, `OutboxProcessor` the tenant and the message on those of background work. Metrics (`SalesMetrics`, `EInvoicingMetrics`) carry no tenant and are recorded after the commit. A database command outside of a request and a message is not traced.
- **Rate limit** ([ADR-0029](docs/adr/0029-rate-limit-per-user.md), `Platform/Security/RateLimits`): a bucket of tokens for every user, checked between the authentication and the authorization; `429` with `Retry-After`. Health probes have none.
- **Audit trail** ([ADR-0030](docs/adr/0030-the-database-records-changes.md), BR-36, BR-37, `src/MiniErp.Platform/Auditing/`): a trigger on every table of a tenant (except the outbox, the idempotency keys and the trail itself) calls `platform.record_change()`. `Platform/Database/DatabaseSession` tells every opened connection who the user is; code that opens a connection itself does it through that class, or every table answers with an error (ADR-0031). **Every migration that creates a table adds the trigger** (every change, or only those past the application), and names the columns with secrets. Old entries are deleted only by `platform.delete_old_audit_entries`.
- **Login of the UI** ([ADR-0033](docs/adr/0033-login-on-the-server.md), `src/MiniErp.Web/`): a separate program between the browser and the API, which it knows only over HTTP. `LoginRegistration` does the login at Keycloak and the cookie, which holds only the key of a session; `Sessions` keeps the tokens in memory and decides when a session ends; `AccessTokens` renews a token once for all requests that wait for it; `ApiForwarding` sends `/api` on with the token; `CsrfProtection` refuses every method except `GET` and `HEAD` without `X-CSRF: 1`. Never put a token in an answer to the browser, never add CORS here, and never let a `GET` of the API change anything. Every login asks for the password ([ADR-0035](docs/adr/0035-every-login-asks-for-the-password.md)), so the session at Keycloak lets nobody in; it only has to outlive the one here, or the renewal of a token is refused. The logout is a request of the server to Keycloak with the refresh token, because the usual one would put the ID token in the address of the browser; revoking the token instead leaves a session that another program uses too.
- **Containers** ([ADR-0034](docs/adr/0034-the-whole-system-in-containers.md), `compose.app.yaml`): our programs run there as in production. **A new program or a new required setting is added there too.** Keycloak has two addresses, one for the browser and one between containers; the addresses it announces for the browser cannot be reached from a container.
- **E-invoice simulator** ([ADR-0020](docs/adr/0020-e-invoice-simulator.md), `src/MiniErp.EInvoiceSimulator/`): a separate program with its own database that stands in for SEF, reached only over HTTP. `SefEndpoints` follows the documented API of SEF, `PlannedFailures` refuses requests or loses answers at the set rates, `ControlEndpoints` (`/simulator/...`) changes the settings and decides as the buyer. It proves how failures are handled, never that SEF would accept an invoice.
- **Submission of e-invoices** ([ADR-0021](docs/adr/0021-e-invoice-submission.md), BR-27, `src/Modules/MiniErp.Invoicing/EInvoicing/`): posting an invoice saves an `EInvoiceSubmission` and, when the company has an API key, a message; `SubmitEInvoiceHandler` makes one attempt, `EInvoiceDocument` builds the UBL from the posted invoice, `SefClient` sorts the answer into sent, refused (never repeated automatically) and none (repeated with the same request id; a refusal after it counts as unanswered). Every attempt is an `EInvoiceAttempt` row. `SefCircuits` (circuit breakers for all tenants, one for each kind of request, [ADR-0023](docs/adr/0023-sending-stops-while-sef-does-not-answer.md), BR-29) stops the requests while SEF answers nobody; every request to SEF goes through its own, and a message that could not be sent is postponed without counting the attempt (`OutboxPostponedException`). The API key is encrypted with Data Protection, whose keys are in `DataProtection:KeyDirectory`.
- **Buyers' decisions** ([ADR-0024](docs/adr/0024-buyer-decisions-are-read-once-a-day.md), BR-30): `ReadStatusChangesHandler` reads one past day for one company and leaves the message for the next day in the same transaction; the first comes with the API key. A failure must not end this chain: put the day off instead of throwing on the last attempt. `CheckEInvoiceStatusHandler` asks about one invoice after a lost answer, or when its days are too old to be read, `EInvoiceStatusEndpoints` when a person wants to know at once.
- **Credit memos** ([ADR-0025](docs/adr/0025-credit-memos-correct-a-posted-invoice.md), BR-31, BR-32, `src/Modules/MiniErp.Invoicing/CreditMemos/`): a posted document that takes back quantities of an invoice or a part of their price. `CreditableLine` says what earlier credit memos left of an invoice line. The order is locked first (`ISalesOrderInvoicing.TryLockForCreditAsync`), then everything is checked. The state of the e-invoice decides what can be credited; `Withdrawn` is a submission that will never be sent. The layouts of the printed documents share only `Printing/PdfLayout` and `Printing/PrintedText`.
- **Credit memos at SEF** ([ADR-0026](docs/adr/0026-corrections-at-sef.md), BR-33, BR-34): `EInvoiceSubmission` holds invoices and credit memos (`Kind`); its `Id` is the id of the document, and `InvoiceId` the invoice it is about, so a query for the submission of an invoice uses `OfInvoice(id)`. A whole credit cancels the invoice (`SefClient.CancelAsync`, which has no request id: after a refusal the status of the invoice decides), a part is a UBL `CreditNote`. `IsCorrectionOpen` and `IsInDispute` say what waits: `InvoiceEndpoints` leaves the goods of an open correction out, `CreditMemoEndpoints` refuses while one is rejected, or cancelled at SEF, and not settled.
- **Shipment reversals** ([ADR-0027](docs/adr/0027-shipments-are-reversed-by-quantity.md), BR-35, `src/Modules/MiniErp.Sales/Shipments/`): `SalesOrder.Reverse` decides from `IsRemainderClosed` whether the goods wait for the order again or are closed, and the status that follows; `IStockShipments.ReverseAsync` writes the ledger and reserves them. `ReversedQuantities` adds up what came back, also for what an invoice may charge (`SalesOrderInvoicing.ShippedOf`). The order's row is locked before anything is read.

## Endpoint conventions (see `src/Modules/MiniErp.Catalog/Items/` as the reference)

- One folder per feature inside a module: entity, request/response records (`*Contracts.cs`), validation, endpoints. All `internal`.
- Each endpoint requires a permission (`.RequireAuthorization(Permissions.X)`) and returns typed results (`Results<Ok<T>, NotFound, ValidationProblem, ...>`), so OpenAPI lists every response.
- Validation returns `TypedResults.ValidationProblem(errors)` keyed by field name; business conflicts return a Problem with a stable `code` extension (e.g. `catalog.duplicate_sku`).
- Another tenant's id is simply not found by the filtered query, so it answers 404 (BR-13); in a request body it answers 400 on its field, the same as an unknown id.
- Updates use optimistic concurrency: responses carry `ETag` (the row's `xmin`); `PUT` requires `If-Match` (428 without it, 412 on a stale version) via `Platform/Http/ConcurrencyHeaders`. A document with lines has one ETag, the header's: every change of a line needs it and changes the header row too (`Sales/Orders/SalesOrderLineEndpoints.cs`).
- Business operations are actions (`POST /items/{id}/block`), not field edits; master data is blocked, not deleted: there is no delete endpoint, and BR-12 forbids deleting an item or warehouse that has ledger entries.
- Enums travel as names (`"Standard"`), money as `decimal` with 2 decimals (BR-10).
- Tests: one class per feature under `tests/MiniErp.IntegrationTests/<Module>/`, fresh tenant ids per test, a cross-tenant test that tries every endpoint, and the business rule id in the test name.

## Prerequisites

- .NET SDK 10
- Docker with Linux containers (Docker Desktop with the WSL 2 backend on Windows; see [ADR-0010](docs/adr/0010-docker-desktop-for-local-containers.md))

## Repository layout

```
MiniErp.slnx                 solution (XML .slnx format)
global.json                  pins the .NET SDK; opts dotnet test into Microsoft.Testing.Platform
Directory.Build.props        shared build settings: net10.0, nullable, warnings as errors
Directory.Packages.props     every NuGet version, with its licence (central package management)
compose.yaml                 local infrastructure: PostgreSQL 18, Keycloak and the OpenTelemetry dashboard
compose.app.yaml             adds our programs in containers, to try the whole system with Docker alone (ADR-0034); not for development
Dockerfile, .dockerignore    the images of our programs, one target for each
deploy/app/check.sh          checks the whole system in containers through MiniErp.Web; CI runs it
.env.example                 optional overrides for compose.yaml (copy to the git-ignored .env)
deploy/keycloak/             realm imported by Keycloak on start: tenants Alfa and Beta, one user per role
deploy/postgres/init/        run by PostgreSQL on an empty volume (and by the tests): creates the application role mini_erp_app and the database of the e-invoice simulator
src/MiniErp.Api/             API host: wires modules together, no business logic; connects as the application role
  Hosting/                   observability (OpenTelemetry), health endpoints, OpenAPI bearer scheme, the encryption keys (Data Protection)
src/MiniErp.DemoData/        console program that fills the demo companies Alfa and Beta through the running API; knows it only over HTTP
src/MiniErp.EInvoiceSimulator/  stands in for SEF: slow and failing on purpose, own database, shares no code with the rest (ADR-0020)
src/MiniErp.Migrator/        console program that applies every module's migrations as the database owner (ADR-0012)
src/MiniErp.Web/             between the browser and the API: login, sessions, forwarding; will serve the UI (ADR-0033)
src/MiniErp.Platform/        shared building blocks: module endpoint convention, Database/ (NpgsqlDataSource, ModuleDbContext, cross-module transaction, tenant interceptor, migration runner, health check), Security/ (JWT, permissions, tenant context, rate limits, /api/platform/me), Numbering/ (number series), Companies/ (the tenant's own company, its logo and bank accounts, checks of the PIB, the registration number and the address), Amounts/ (rounding and VAT per rate, BR-10), Printing/ (HTML to PDF with its own fonts, ADR-0017), Idempotency/ (the `Idempotency-Key` header), Auditing/ (the audit trail and its settings), Outbox/ (messages for work after a commit, their dispatcher, the failed ones and their restart), PlatformDbContext + Migrations/ (schema platform)
dotnet-tools.json            local tools: dotnet-ef (MIT) (run `dotnet tool restore` once)
src/Modules/MiniErp.<Name>/  one project per module: Catalog (items, units of measure, VAT exemption reasons), Sales (customers, payment terms, sales orders, posted shipments and their reversals), Inventory (warehouses, stock receipts and adjustments, ledger, balances, reservations), Invoicing (posted invoices, credit memos, the submission of invoices as e-invoices); each with its DbContext and Migrations/
src/Modules/MiniErp.<Name>.Contracts/  what a module offers other modules (ADR-0011): interfaces and records only; today Catalog (ICatalogItems), Inventory (IInventoryWarehouses, IStockReservations, IStockShipments), Sales (ISalesOrderInvoicing) and Invoicing (IInvoicedShipments)
load/                        load test (Locust, MIT, in a container): a history of 100,000 orders, the scenario, the checks of the data, how to run it and the measured numbers
tests/MiniErp.ArchitectureTests/  module boundary rules (ADR-0001), checked on the compiled assemblies
tests/MiniErp.UnitTests/           rules of the domain that need no database; the only project that may see the internals of a module
tests/MiniErp.IntegrationTests/   the real API in memory against PostgreSQL in Docker (Testcontainers), migrated by the migrator's code
.github/workflows/ci.yml     build + test, and the whole system in containers, on every push to main and every pull request
.claude/skills/              skill library: one runbook per folder (see "Skill library" below)
.claude/agents/              mini-erp-reviewer: the read-only code review before a pull request (working agreement 5)
```

Each module exposes only `<Name>Module` (with `Add<Name>Module` and `Map<Name>Module`) and the migration classes EF Core generates as public in `MiniErp.<Name>.Migrations`; everything else is `internal`. A module never references another module's project; it may reference another module's `MiniErp.<Name>.Contracts` project, which holds only public interfaces and records (ADR-0011).

## Commands

```bash
docker compose up -d                       # start PostgreSQL, Keycloak and the dashboard
dotnet build                               # build everything
dotnet test                                # run all tests; integration tests need Docker running
dotnet run --project src/MiniErp.Migrator  # apply pending migrations as the database owner (after every pull with new migrations)
dotnet run --project src/MiniErp.Api       # start the API on http://localhost:5100, as the application role
dotnet run --project src/MiniErp.Web       # the login of the UI on http://localhost:5300; needs the API
dotnet run --project src/MiniErp.DemoData  # fill the demo companies through the running API (can run again)
docker compose -f compose.yaml -f compose.app.yaml up --build   # everything in containers, a project of its own; stop the other one first
docker compose down                        # stop the containers (add -v to delete the database volume)
```

A database volume created before the application role existed has no `mini_erp_app`: the init script runs only on an empty volume. Recreate it once with `docker compose down -v`, then `up -d` and the migrator.

Migrations (one set per module DbContext; the API project is the startup project):

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/Modules/MiniErp.Catalog --startup-project src/MiniErp.Api --context CatalogDbContext --output-dir Migrations
```

Platform uses `--project src/MiniErp.Platform --context PlatformDbContext`. A module context needs an `IDesignTimeDbContextFactory` (see `CatalogDbContextDesignTimeFactory`) so `dotnet ef` can build it without a tenant.

| URL (development) | What |
|---|---|
| http://localhost:5100/scalar | API reference (Scalar UI over the OpenAPI document) |
| http://localhost:5100/openapi/v1.json | OpenAPI document |
| http://localhost:5100/health/live, /health/ready | liveness (process up) and readiness (PostgreSQL reachable) |
| http://localhost:5300 | login of the UI (`dotnet run --project src/MiniErp.Web`); the UI is not built yet |
| http://localhost:5200/scalar | e-invoice simulator (`dotnet run --project src/MiniErp.EInvoiceSimulator`) |
| http://localhost:18888 | dashboard: logs and traces from the API, `MiniErp.Web` and the simulator, metrics from the API |
| http://localhost:8180 | Keycloak admin console (admin / admin), realm `mini-erp` |
| http://localhost:5100/api/platform/me | who the API thinks you are: user, tenant, roles, permissions |

Local users (password `dev-password`): `alfa.admin`, `alfa.sales`, `alfa.warehouse`, `alfa.finance` and the same four for `beta`. Get a token for manual calls (development client, password grant):

```bash
curl -s http://localhost:8180/realms/mini-erp/protocol/openid-connect/token -d grant_type=password -d client_id=mini-erp-dev -d username=alfa.sales -d password=dev-password
```

Errors are RFC 9457 Problem Details (`application/problem+json`). Telemetry is exported only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set (the `http` launch profiles of the API, `MiniErp.Web` and the simulator set it to the dashboard).

## Skill library

`.claude/skills/` holds runbooks grounded in this code, its tests and its git history (the end of each skill says when it was written and how to verify it again). This file states the rules; a skill adds the how, the checklists and the traps. If a skill and this file disagree, this file wins and the skill is fixed.

| Skill | Load it for |
|---|---|
| `mini-erp-change-control` | branches, commits, pull requests, the licence check for a dependency, whether a change needs an ADR, the planted-bug check |
| `mini-erp-architecture-contract` | why the system is built this way, the invariants with the test that proves each, what is decided but not built, open design questions |
| `mini-erp-build-and-run` | fresh clone, build, test, run, tokens for the demo users, local URLs, traps |
| `mini-erp-config-and-flags` | every setting, port, version and constant, and how to add a setting |
| `mini-erp-add-feature` | the recipe for an entity, endpoint, migration, permission or a module's first DbContext |
| `mini-erp-testing-and-qa` | the fixtures, the required tests per feature, the cross-tenant test, the standard for a concurrency proof, which rules have a test |
| `mini-erp-docs-and-writing` | which document to update when, the ADR lifecycle, house style, known disagreements between documents and code |
| `mini-erp-claims-and-evidence` | what the README, the specification and other documents may claim, and the test, measurement or code that proves each claim |

Routes: a feature needs `change-control` → `add-feature` → `testing-and-qa` → `docs-and-writing` → `claims-and-evidence`; a change in `src/MiniErp.Platform` starts with `architecture-contract`; anything that fails to build, run or connect starts with `build-and-run`.

Planned, not written (each waits for something real to ground it):

| Skill | Waits for |
|---|---|
| `mini-erp-debugging-playbook`, `mini-erp-failure-archaeology` | real failure history; phases 1 to 3 have no reverts and no production incidents to record |
| `mini-erp-domain-reference` | a domain question that the specification and the ADRs do not answer; posting and the ledger are in code since phase 2, e-invoicing since phase 3 |
| `mini-erp-diagnostics-and-tooling` | measurements to interpret (traces, the phase 4 load test) |
