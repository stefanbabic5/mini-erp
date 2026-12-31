# mini-erp

A multi-tenant ERP backend on .NET 10: **catalog → inventory → sales orders → shipments → invoices → e-invoice submission**, modelled on how Microsoft Dynamics 365 Business Central posts documents and rebuilt from scratch.

A personal project whose aim is to get the hard parts of backend development right: concurrency, transactional integrity, isolation between companies, and resilience to an unreliable external system.

> **Status:** phases 1 to 3 of 4 are complete: the foundation, authentication and tenant isolation, number series, items and customers; warehouses, stock receipts and adjustments on a database-enforced append-only ledger, and sales orders from draft through release with stock reservation to partial shipments and closing the remainder; then invoicing: invoices can be posted for what was shipped, with numbers without gaps, and downloaded as a PDF in Serbian or English with the company's logo and bank account; posted invoices are sent as e-invoices to a simulator of the Serbian e-invoice system, and what the buyer decided is read back; an invoice can be corrected with a credit memo, which cancels or corrects the e-invoice too; goods of a shipment can be taken back into the warehouse. Phase 4 is in progress: the measurements, the hardening, the demo data, the unit tests of the domain, the login of the UI and the whole system in containers are done, the UI itself remains ([roadmap](#roadmap)). This README only claims what the code and its tests show.

## What is built in

- **Tenant isolation you can't forget:** several companies share one database. In a request the tenant comes only from the access token; an EF Core query filter adds it to every query and a `SaveChanges` interceptor refuses writes to another tenant's rows. PostgreSQL is the second guard: row-level security shows a connection only the rows of its tenant, and a test runs queries without any filter on every table and gets no row of another tenant ([ADR-0031](docs/adr/0031-row-level-security.md)). Every item, customer, warehouse and sales order endpoint has a test that tries to reach another tenant's data and gets 404; the number series have their own isolation test.
- **Secure by default:** every endpoint requires an authenticated user with a tenant unless it explicitly opts out; endpoints require *permissions*, and roles map to permissions in one place.
- **The browser never holds a token:** the login of the future UI is on the server. The browser gets a cookie that no script can read, and a change without a header that other sites cannot send is refused before it reaches the API; tests look for every token in everything the browser gets ([ADR-0033](docs/adr/0033-login-on-the-server.md)).
- **No lost updates:** responses carry an `ETag` (PostgreSQL's row version); updates need `If-Match`, and a stale version answers 412 instead of overwriting someone else's change.
- **Correct under concurrency:** numbers from a number series (customers, orders, receipts, adjustments) come from one atomic upsert; a test fires 50 parallel requests and gets exactly 50 distinct, consecutive numbers. Invoices take their number in the posting's transaction: of 16 parallel postings 8 are rolled back, and the other 8 get exactly the numbers 1 to 8 ([ADR-0009](docs/adr/0009-document-numbering.md)).
- **Module boundaries enforced by tests:** a modular monolith whose architecture tests fail the build when a module reaches into another; modules call each other only through small contracts projects ([ADR-0011](docs/adr/0011-module-contracts-projects.md)).
- **Stock that adds up:** a stock receipt writes ledger entries and the balance in one transaction; a test posts 20 receipts for the same item in parallel and the balance is exactly 20, and another test checks that every balance equals the sum of its ledger entries. Stock never goes below zero: 20 parallel adjustments each take one unit out of 10, exactly 10 succeed and the rest answer 409; the database refuses a negative balance too.
- **No overselling:** releasing a sales order reserves its stock, all lines or none. A test releases 20 orders at the same moment against stock for 8: exactly 8 succeed, the rest answer 409, and what is available never goes below zero ([ADR-0008](docs/adr/0008-stock-reservation-concurrency.md)). The order's status and the reservations live in two modules and are saved in one transaction; when the stock falls short, a test finds the order still a draft and nothing reserved ([ADR-0013](docs/adr/0013-cross-module-transactions.md)).
- **Shipments that move everything at once:** posting a shipment writes the document, the ledger entries, the balances, the reservations and the order's shipped quantities in one transaction across two modules. A test sends the same partial shipment 10 times in parallel: exactly one is posted, the rest answer 412.
- **Requests that are safe to repeat:** a client that got no answer sends the same `POST` again with the same `Idempotency-Key` and gets the original response, while the work is done once. The key is saved in the same transaction as the work. A test sends one receipt 10 times in parallel under one key: it is posted once and all 10 get the same answer; another repeats every `POST` of the API ([ADR-0015](docs/adr/0015-idempotency-keys.md)).
- **Background work that is not lost:** work for after a commit, such as a call to another system, is saved as a message in the same transaction, and a dispatcher inside the API does it at least once, with growing pauses after a failure. In a test 12 dispatchers empty an outbox of 60 messages at the same moment and process each message once; in others the dispatcher dies in the middle and the message is taken again ([ADR-0005](docs/adr/0005-transactional-outbox.md), [ADR-0019](docs/adr/0019-outbox-messages-are-leased.md)). The submission of e-invoices uses it.
- **E-invoices that are not sent twice:** when the other system takes an invoice and its answer is lost, nobody knows whether it has it. The request is repeated with the same id, which that system recognises. A test loses the answer on purpose, repeats, and finds one invoice at the simulator. A refused invoice waits for a person instead of being repeated, a refusal after a lost answer counts as unknown, and every attempt is recorded ([ADR-0021](docs/adr/0021-e-invoice-submission.md)). When that system answers nobody, a circuit breaker stops the requests and the waiting invoices keep their attempts; a test holds an outage of two hours, after which all of them are sent without anyone's help ([ADR-0023](docs/adr/0023-sending-stops-while-sef-does-not-answer.md)). In another test 30 % of the requests fail, and each of 25 invoices arrives once and ends accepted or rejected ([ADR-0024](docs/adr/0024-buyer-decisions-are-read-once-a-day.md)). The documents follow the UBL 2.1 schema; no invoice has been sent to the real SEF.
- **History the application cannot rewrite:** the API connects as a database role that may only read and insert ledger entries and posted documents; tests show PostgreSQL refusing an `UPDATE` or `DELETE` on them, and list the role's privileges on every table. Migrations run as the owner in a separate migrator, so the API never holds the owner's password ([ADR-0012](docs/adr/0012-database-roles-and-privileges.md)).
- **Every change has a name:** triggers record who changed a price, a customer or an order, when, and from which value, in the transaction of the change. Tests change rows past the API, directly in the database, and find them in the trail marked as such ([ADR-0030](docs/adr/0030-the-database-records-changes.md)).
- **Real infrastructure in tests:** integration tests run the real API against PostgreSQL in Docker (Testcontainers), with tokens signed by the tests, so CI needs nothing but Docker.

## Quick start

**Only to try it**, with nothing but Docker: this builds and starts everything, with data for the two demo companies ([ADR-0034](docs/adr/0034-the-whole-system-in-containers.md)). The first start downloads and builds for some minutes.

```bash
git clone https://github.com/stefanbabic5/mini-erp.git
cd mini-erp
docker compose -f compose.yaml -f compose.app.yaml up --build
```

Then open http://localhost:5300 and log in as `alfa.sales` with `dev-password`. The UI is not built yet, so for now you see who the API thinks you are; the API itself is on http://localhost:5100. The programs run as in production, so the API references (`/scalar`) are not there. Ctrl+C stops everything, and the same command with `down -v` instead of `up --build` deletes it with its data. It is for one machine and not for hosting: the passwords are in this repository and there is no HTTPS.

**To develop**, the programs run on the host. Both ways use the same ports, so stop one before starting the other. Requirements: [.NET SDK 10](https://dotnet.microsoft.com/download) and Docker with Linux containers.

```bash
git clone https://github.com/stefanbabic5/mini-erp.git
cd mini-erp
docker compose up -d                        # PostgreSQL, Keycloak, telemetry dashboard
dotnet run --project src/MiniErp.Migrator   # creates or updates the schema, as the database owner
dotnet run --project src/MiniErp.Api        # API on http://localhost:5100, as the application role
dotnet run --project src/MiniErp.DemoData   # in a second terminal: data for the two demo companies, through the API
```

**Alfa** gets master data, stock and five orders: a draft, a released one, a partly and a fully shipped one, and an invoiced one. **Beta** gets a few records and one draft, enough to see that the companies are separate: both have an item `BOOK-WOOD` and an order `SO-00001`, with different content. The last command can run again: it adds master data and stock that are missing, changes nothing, and writes the example orders only for a company that has no orders, when nothing they need is blocked, incomplete or short of stock; otherwise it says why not. If the API refuses something else, the command reports it, goes on with the other company and ends with an error.

Stop the API and run the migrator again after pulling new migrations. A local database created before the application role existed must be recreated once: `docker compose down -v`, then the commands above.

The e-invoice simulator stands in for SEF, the Serbian e-invoice system, and is slow and fails on purpose ([ADR-0020](docs/adr/0020-e-invoice-simulator.md)). The API sends posted invoices to it once the company has an API key; the demo companies have one. The invoice of the demo data waits until the simulator runs. To run it and change how often it fails:

```bash
dotnet run --project src/MiniErp.EInvoiceSimulator   # http://localhost:5200, reference on /scalar
curl -X PATCH -H "Content-Type: application/json" -d '{"failureRate":1,"lostResponseRate":0}' http://localhost:5200/simulator/settings      # an outage
curl -X PATCH -H "Content-Type: application/json" -d '{"failureRate":0.15,"lostResponseRate":0.15}' http://localhost:5200/simulator/settings   # back to the start values
```

The database of the simulator is created with the PostgreSQL volume. For a volume from before the simulator, run `docker compose up -d` and then this once:

```bash
docker compose exec postgres sh -c "psql -U mini_erp -d mini_erp -f /docker-entrypoint-initdb.d/02-e-invoice-simulator.sql"
```

`MiniErp.Web` will serve the UI, which is not built yet. Its login works already: open http://localhost:5300, log in as a demo user, and see who the API thinks you are.

```bash
dotnet run --project src/MiniErp.Web   # http://localhost:5300, needs the API
```

A Keycloak container from before it does not know this program: `docker compose up -d --force-recreate keycloak` imports the realm again.

To call the API directly, get a token for a demo user:

```bash
TOKEN=$(curl -s http://localhost:8180/realms/mini-erp/protocol/openid-connect/token \
  -d grant_type=password -d client_id=mini-erp-dev -d username=alfa.sales -d password=dev-password \
  | sed -E 's/.*"access_token":"([^"]+)".*/\1/')

curl -s -H "Authorization: Bearer $TOKEN" http://localhost:5100/api/platform/me
```

| | |
|---|---|
| API reference (Scalar, paste the token under *Authentication*) | http://localhost:5100/scalar |
| Login of the UI | http://localhost:5300 |
| E-invoice simulator (Scalar) | http://localhost:5200/scalar |
| Telemetry dashboard (logs, traces, metrics) | http://localhost:18888 |
| Keycloak admin console (`admin` / `admin`) | http://localhost:8180 |

Demo users, all with password `dev-password`: `alfa.admin`, `alfa.sales`, `alfa.warehouse`, `alfa.finance`, and the same four for tenant `beta`. These credentials exist only in the local development realm.

Run the tests (Docker must be running):

```bash
dotnet test
```

## What works today

| Area | Endpoints | Rules |
|---|---|---|
| **Identity** | `GET /api/platform/me` | JWT from Keycloak; user, tenant, roles and resulting permissions |
| **Number series** | `GET`, `PUT /api/platform/number-series/{code}` (Admin) | per-tenant counters, gaps allowed, never duplicated (BR-09); the series for invoices and credit memos count every year from 1 without gaps, and its format is set per year with `PUT .../INV/{year}` until the year has a number |
| **Units of measure** | `/api/catalog/units-of-measure`: list, get, create, update | what items are counted in: the tenant's own code, printed on the invoice next to the quantity, and the official code for e-invoices (only its form is checked); an order line copies both from the item (BR-25) |
| **VAT exemption reasons** | `/api/catalog/vat-exemption-reasons`: list, get, create, update | why an item has no VAT, entered by finance: the official code for e-invoices (only its form is checked), the VAT category and the text in Serbian and English; an order line copies it from the item and the invoice prints it (BR-23) |
| **Company** | `GET`, `PUT /api/platform/company` (changed by Admin, read by everyone in the tenant) | the tenant's own name, PIB, registration number (BR-15) and address with postal code and city (BR-22); one per tenant, entered by the first `PUT`; a later change needs `If-Match`. `GET`, `PUT`, `DELETE /api/platform/company/logo`: a PNG of at most 1 MB, printed on the invoices |
| **Bank accounts** | `/api/platform/company/bank-accounts`: list, get, create, update, make main (changed by Admin, read by everyone in the tenant) | the accounts the company is paid to, in dinars, with the control number checked; the first one is the main one, exactly one is at any time, and the current one is printed on every invoice (BR-21) |
| **Items** | `/api/catalog/items`: list, get, create, update, block, unblock | SKU unique per tenant, lower case stored as upper case; price with 2 decimals (BR-10); VAT 20 / 10 / 0 %; an exempt item needs a VAT exemption reason (BR-23); every item needs a unit of measure (BR-25), which is fixed once the item was posted (BR-28); blocked instead of deleted: no delete endpoint (BR-11, BR-12) |
| **Customers** | `/api/sales/customers`: list, get, create, update, block, unblock | number from the CUST series; PIB check digit and registration number (BR-15); an address with postal code and city (BR-22); PIB unique per tenant; an optional language, `sr` or `en`, for the printed documents; optional payment terms |
| **Payment terms** | `/api/sales/payment-terms`: list, get, create, update; `PUT /api/sales/orders/{id}/payment-terms` | how many days a customer has to pay, entered by finance; an order copies them from its customer (BR-08) and can be given others until it is invoiced; they give an invoice its due date (BR-20) |
| **Sales orders** | `/api/sales/orders`: list, get, create, change the date, release, reopen, cancel, close the remainder; `/api/sales/orders/{id}/lines`: add, change, remove | number from the SO series; the order date is today's date in Belgrade unless one is sent, and a draft's date changes with `If-Match`; a copy of the customer's name, PIB, registration number, address and language (BR-08); a blocked customer or warehouse answers 409 (BR-11, BR-17); the list pages by cursor, newest first. A line copies the item's name, unit, price and VAT rate (BR-08), the price can be agreed per order, the order stores its amounts, with VAT calculated per rate from the sum of the lines (BR-10); each line shows what was shipped, given up and is still outstanding (BR-16); one ETag covers the order with its lines; a blocked item (BR-11) or one already on the order (BR-18) answers 409. Release needs `If-Match` and reserves every line or none; a shortage answers 409 with the items that fall short (BR-02), a blocked customer, item or warehouse answers 409, a line in a unit the item no longer has too (BR-28), and the lines and the date of a released order cannot be changed (BR-07). Reopen makes it a draft again, cancel ends a draft or a released order for good, with nothing outstanding; closing the remainder gives up what a partially shipped order has not shipped, for good (BR-16); all three need `If-Match` and give the reserved stock back |
| **Shipments** | `POST /api/sales/orders/{id}/shipments`, `GET /api/sales/shipments/{id}` | posted by the warehouse; needs `If-Match` and lists each line with its quantity; number from the SHIP series; what is not shipped stays reserved as a back order (BR-16); more than is outstanding refuses the whole shipment with 409 `sales.quantity_exceeds_outstanding` (BR-04); a blocked customer stops it (BR-11), a blocked item or warehouse does not (BR-17); the document keeps its own copy of the customer and the items (BR-08) and cannot be changed (BR-06); an order with something shipped can no longer be reopened or cancelled, unless all of it came back |
| **Shipment reversals** | `POST /api/sales/shipments/{id}/reversals`, `GET /api/sales/shipment-reversals/{id}` | posted by the warehouse when goods of a shipment come back, in full or in parts, never more than it took out (BR-35); needs `If-Match` with the order's ETag; goods that an invoice charges need a credit memo first (409 `sales.shipment_is_invoiced`); they are reserved for the order again at once, or available to everyone when its remainder was closed; number from the SHIPR series |
| **Invoices** | `POST /api/sales/orders/{id}/invoices`, `GET /api/invoicing/invoices/{id}`, `GET .../{id}/pdf` | posted by finance for what was shipped, in full or in parts; needs `If-Match` and lists each line with its quantity; more than was shipped and is not invoiced yet refuses the whole invoice with 409 `invoicing.quantity_exceeds_shipped` (BR-05); number from the INV series, without gaps, in the year of the posting date (BR-09), which is not in the future and not before a shipment it charges (BR-19); VAT per rate (BR-10); records which shipments each line charges, the oldest first; keeps its own copy of the seller, the customer, the items and the prices (BR-08) and cannot be changed (BR-06); refused until the company information is entered and complete (BR-22), when an exempt line has no reason or VAT category (BR-23) or a line no unit of measure (BR-25), and when two reasons share a category (BR-26) |
| **Credit memos** | `POST /api/invoicing/invoices/{id}/credit-memos`, `GET /api/invoicing/credit-memos/{id}`, `GET .../{id}/pdf` | posted by finance to take back quantities of an invoice or a part of their price, never more than is left of it (BR-31); needs `If-Match` with the order's ETag; a credited quantity can be invoiced again; what can be credited depends on the state of the e-invoice (BR-32); its own numbers without gaps; it cancels the e-invoice, or corrects it with a credit note (BR-33), and the goods can be invoiced again once the other system has it (BR-34); `GET .../{id}/e-invoice` shows how far it is, with the same actions as for an invoice, and `POST .../e-invoice/settle` ends the case of one that was rejected, refused or never answered |
| **E-invoices** | `GET`, `PUT /api/invoicing/e-invoicing-key` (Admin), `GET /api/invoicing/e-invoices`, `GET /api/invoicing/invoices/{id}/e-invoice`, `POST .../submit`, `POST .../confirm-not-received`, `POST .../check-status`, `GET /api/invoicing/e-invoices/status-reading` | every posted invoice is sent to SEF (here the simulator) as UBL, in the background and at most once, unless finance wrongly confirms that SEF does not have it; without an API key it is posted and waits; a refused or unanswered one is started again by finance, who can also confirm that SEF does not have an unanswered one; during an outage nothing is sent and the submission shows since when it waits (BR-29); what the buyer decided is read every morning, or at once for one invoice (BR-30); every attempt is listed with its outcome (BR-27). The API key is saved encrypted and never returned |
| **Audit trail** | `GET /api/platform/audit/entries`; `GET`, `PUT /api/platform/audit/settings` (read by Admin and Finance, changed by Admin) | who changed what, when, and the old and new values (BR-36); on or off for the tenant, and kept for 6 to 120 months (BR-37) |
| **Stock receipts** | `/api/inventory/receipts`: post, get | one document with lines, all or nothing; number from the RCPT series; every line becomes a ledger entry and raises the balance in the same transaction; unknown or another tenant's item or warehouse answers 400 |
| **Stock adjustments** | `/api/inventory/adjustments`: post, get | stock found or lost: each line is a positive or negative adjustment; a reason is required; number from the ADJ series; a line that would take more than is available refuses the whole document with 409 `inventory.insufficient_stock` (BR-03) |
| **Stock** | `GET /api/inventory/balances` | on hand, reserved and available per item and warehouse, filtered by warehouse and item |
| **Warehouses** | `/api/inventory/warehouses`: list, get, create, update, block, unblock | code of A-Z and 0-9, at most 10 characters (lower case is stored as upper case), unique per tenant and fixed once created; no delete endpoint (BR-12); a blocked warehouse refuses stock receipts with 409 `inventory.warehouse_blocked` but still takes adjustments (BR-17) |
| **Failed background work** | `GET /api/platform/outbox/failed`, `POST /api/platform/outbox/{id}/restart` (Finance, Admin) | messages of the outbox that failed at all 8 attempts, with the last error; a restart gives one all its attempts again (BR-24). The messages of today send e-invoices and corrections, and read what the buyers decided |
| **Health** | `/health/live`, `/health/ready` | readiness fails while PostgreSQL is unreachable |

Every `POST` that changes something accepts an optional `Idempotency-Key` header: a repeat with the same key and body returns the original response and does the work once; the same key with another request answers 422 (BR-14).

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) Problem Details, with field errors for validation and a stable `code` for business conflicts (e.g. `catalog.duplicate_sku`).

## Architecture

```mermaid
flowchart LR
  client["Client<br/>(Scalar, curl)"] -->|"Bearer JWT"| api
  browser["Browser"] -->|"cookie"| web["MiniErp.Web<br/>login · sessions"]
  web -->|"Bearer JWT"| api

  subgraph host["MiniErp.Api (one deployable)"]
    api["API host<br/>auth · Problem Details · OpenAPI · telemetry"]
    api --> catalog["Catalog<br/>items"]
    api --> sales["Sales<br/>customers · orders · shipments · reversals"]
    api --> inventory["Inventory<br/>warehouses · receipts · ledger · reservations"]
    api --> invoicing["Invoicing<br/>posted invoices · credit memos · e-invoices"]
    catalog --> platform["Platform<br/>tenancy · security · number series"]
    sales --> platform
    inventory --> platform
    invoicing --> platform
    inventory -.->|"ICatalogItems"| catalog
    sales -.->|"IInventoryWarehouses, IStockReservations, IStockShipments"| inventory
    sales -.->|"ICatalogItems"| catalog
    invoicing -.->|"ISalesOrderInvoicing"| sales
    sales -.->|"IInvoicedShipments"| invoicing
  end

  keycloak["Keycloak<br/>(OIDC)"] -.->|"signing keys"| api
  keycloak -.->|"login, tokens"| web
  platform --> pg[("PostgreSQL<br/>one schema per module")]
  catalog --> pg
  sales --> pg
  inventory --> pg
  invoicing --> pg
  invoicing -.->|"UBL over HTTP"| simulator["E-invoice simulator<br/>(stands in for SEF)"]
  api -.->|"OTLP"| dashboard["Telemetry dashboard"]
  simulator -.->|"OTLP"| dashboard
```

- **Modular monolith** ([ADR-0001](docs/adr/0001-modular-monolith.md)): each module owns its PostgreSQL schema, `DbContext` and migrations, and exposes only its registration class (plus the migration classes EF Core generates); architecture tests enforce it.
- **PostgreSQL + EF Core** ([ADR-0002](docs/adr/0002-postgresql-and-ef-core.md)) with `xmin` as the row version.
- **Multi-tenancy** ([ADR-0003](docs/adr/0003-multi-tenancy.md)): shared tables with a tenant column, query filters for reads, an interceptor for writes.
- **Keycloak** ([ADR-0006](docs/adr/0006-keycloak-for-identity.md)) as identity provider; the API only validates tokens.
- **Free dependencies only** ([ADR-0007](docs/adr/0007-free-dependencies-only.md)); every package and its licence is listed in `Directory.Packages.props`.

## Tests

Run on every pull request by [GitHub Actions](.github/workflows/ci.yml):

| Project | What |
|---|---|
| `MiniErp.ArchitectureTests` | module boundaries, contracts projects and no code shared with the e-invoice simulator, the demo data program or `MiniErp.Web`, checked on the compiled assemblies |
| `MiniErp.UnitTests` | rules that need no database: the status a sales order gets from what was shipped, closed and invoiced, the rounding of VAT, the check digit of a PIB, when a session of the UI ends |
| `MiniErp.IntegrationTests` | the real API in memory against PostgreSQL in Docker, connected as the application role: authentication, the permission matrix, a permission on every endpoint, tenant isolation, database privileges, optimistic concurrency, parallel numbering, validation, health probes; and the e-invoice simulator, the demo data, and the login of `MiniErp.Web` with stand-ins for Keycloak and the API |
| [`deploy/app/check.sh`](deploy/app/check.sh) | the whole system in containers, started twice: login through the real Keycloak, the demo data, the PDF of an invoice, its way to the e-invoice simulator, logout |

Tests that prove a business rule carry its id in the name (`BR13_...`, `BR15_...`). Each test works in fresh tenants, so tests never depend on each other's data.

A [load test](load/README.md) is run by hand, over a history of 100,000 orders. One order is about 8 requests, from its draft to the invoice. On one computer (Ryzen 5 5600) that also ran the database and the test itself, on 2026-12-31:

| | Before the protection | With the rate limit, the audit trail and row-level security |
|---|---|---|
| 40 orders a second, half of the requests within | 16 to 17 ms | 22 to 23 ms |
| 40 orders a second, 95% of the requests within | 29 to 51 ms | 39 to 66 ms |
| Failed requests (5xx or no answer) | 0 | 0 |
| Finished a second when 80 orders a second were sent, more than this computer can do | 68 to 72 | 32 to 55 |

After both runs the data was checked: no negative stock, every balance equal to its ledger, and invoice numbers without gaps.

## Documentation

| Document | Contents |
|---|---|
| [Specification](docs/specification.md) | scope, roles and permissions, domain model, business rules (BR-xx), order lifecycle, API conventions, phases |
| [Architecture decisions](docs/adr/README.md) | thirty-five ADRs, each with the rejected alternatives |
| [UI guidelines](docs/ui-guidelines.md) | how the screens of the UI, which is not built yet, look and behave |
| [Load test](load/README.md) | the scenario, how to run it, the measured numbers and what they showed |
| [CLAUDE.md](CLAUDE.md) | working agreements, repository layout, commands and endpoint conventions |

## Roadmap

| Phase | Scope | Status |
|---|---|---|
| 1 | Foundation, auth, tenancy, number series, items, customers | done |
| 2 | Warehouses with blocking, stock receipts and adjustments, an inventory ledger enforced as append-only by the database, sales orders (lines, release with stock reservation under concurrency, reopen, cancel), partial shipments with back order, closing the remainder, idempotency keys on every `POST` | done |
| 3 | Invoices with gapless numbers and their PDF, with the company, payment terms, units of measure and VAT exemption reasons they need; a transactional outbox; a deliberately flaky e-invoice simulator, sending to it with a circuit breaker and reading what the buyer decided; credit memos and shipment reversals | done |
| 4 | Traces and metrics, a load test with published numbers, rate limiting, an audit trail, row-level security, demo data, unit tests of the domain, the whole system in containers, a small Angular UI | in progress |

## License

[MIT](LICENSE)
