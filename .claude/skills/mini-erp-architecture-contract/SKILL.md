---
name: mini-erp-architecture-contract
description: >
  The architecture contract of mini-erp: the load-bearing design decisions with the
  reason for each, the invariants that must hold with the test that proves each, and
  the known weak points stated plainly. Load this BEFORE changing anything in
  src/MiniErp.Platform (ModuleDbContext, TenantSaveChangesInterceptor,
  DatabaseRegistration, SecurityRegistration, RolePermissions, ConcurrencyHeaders,
  NumberSeriesService), before making one module use another, before adding a project
  reference, a public type, a Contracts namespace, a cross-module call or
  transaction, a background job, IgnoreQueryFilters, raw SQL or AllowAnonymous, when
  an architecture test fails, when asked "why is it built this way" or "is this design
  allowed here", and when planning phase 4 work
  to see which decisions are taken, which are not built
  and which design questions are still open. Not a how-to: the
  step-by-step recipe for a feature is mini-erp-add-feature.
---

# mini-erp architecture contract

What must stay true in **mini-erp** (multi-tenant ERP backend, .NET 10, PostgreSQL 18),
and why. The decisions themselves live in `docs/adr/`; this skill does not repeat them.
It maps each decision to the code that implements it, the invariant it creates, the
test that proves the invariant, and the ways a change can break it.

State on 2026-12-30: Catalog has items, units of measure and VAT exemption reasons; Sales has customers, payment terms, orders with lines, release, reopen, cancel and closing the remainder, posted shipments and their reversals;
Inventory has warehouses, stock receipts, adjustments, the ledger, balances and reservations;
Invoicing has posted invoices and submits them as e-invoices through Platform's outbox (ADR-0021). The e-invoice simulator is a separate program (ADR-0020). What
the buyers decided is read once a day (ADR-0024). Credit memos correct a posted invoice (ADR-0025) and are sent to SEF as a cancellation or a credit note (ADR-0026). Goods come back with a shipment reversal (ADR-0027).

Terms, defined once:

- **Module**: one project under `src/Modules/` (Catalog, Inventory, Sales, Invoicing).
  **Platform** (`src/MiniErp.Platform`) is the shared project every module references.
- **Tenant**: one company using the system. Business Central equivalent: a Company
  (not BC's own "tenant", which is a customer's whole environment).
- **`internal`**: visible only inside its own project (assembly).
  `InternalsVisibleTo` opens a project's internals to one named project.
- **DbContext**: EF Core's unit of work and the gateway to the database; here, one per
  module.
- **Query filter**: a condition EF Core adds to every query on an entity type. Think
  of a security filter that code cannot forget to set.
- **Interceptor**: code EF Core runs before `SaveChanges` writes to the database, like
  one `OnBeforeInsert`/`OnBeforeModify` subscriber for every table.
- **`xmin`**: a system column PostgreSQL keeps on every row; it changes on every update.
- **Fallback policy**: the authorization rule applied to an endpoint that declares none.

## 1. The decisions and where they live

| Decision | ADR | Implemented in | Business Central comparison |
|---|---|---|---|
| Modular monolith: one deployable, modules with their own schema and DbContext | [0001](../../../docs/adr/0001-modular-monolith.md) | `src/MiniErp.Api/Program.cs` (wires modules), `src/Modules/MiniErp.<Name>/<Name>Module.cs` | Like apps/extensions that may only use each other's public objects |
| PostgreSQL + EF Core, `xmin` as the row version | [0002](../../../docs/adr/0002-postgresql-and-ef-core.md) | `Platform/Database/DatabaseRegistration.cs`, each `<Name>DbContext` (`.IsRowVersion()` on `Version`) | `xmin` plays the role of the record's `timestamp`/`SystemRowVersion` |
| Shared tables with a tenant column; tenant only from the token | [0003](../../../docs/adr/0003-multi-tenancy.md) | `Platform/Database/ModuleDbContext.cs`, `TenantSaveChangesInterceptor.cs`, `Platform/Security/TenantContext.cs` | BC separates companies by table name; here it is a column plus a filter |
| Keycloak issues tokens; the API only validates them | [0006](../../../docs/adr/0006-keycloak-for-identity.md) | `Platform/Security/SecurityRegistration.cs`, `deploy/keycloak/realm-mini-erp.json` | Like Entra ID in front of BC |
| Permissions, not roles, on endpoints | specification §2 | `Platform/Security/Permissions.cs`, `RolePermissions.cs`, `AuthorizationRequirements.cs` | Permission sets assigned to users |
| Number series: gaps allowed for CUST/SO/SHIP/SHIPR/RCPT/ADJ | [0009](../../../docs/adr/0009-document-numbering.md) | `Platform/Numbering/NumberSeriesService.cs` | No. Series |
| Number series without gaps, one counter per year of the document's date: INV, CM | [0009](../../../docs/adr/0009-document-numbering.md) | `Platform/Numbering/GaplessNumberSeries.cs` | No. Series Line with a Starting Date, one line per year |
| Append-only inventory ledger with a balance projection, written in one transaction | [0004](../../../docs/adr/0004-append-only-inventory-ledger.md) | `Inventory/Ledger/` | Item Ledger Entry; BC adds the entries up instead of storing a balance |
| Stock is reserved with optimistic concurrency and a retry of the whole unit of work | [0008](../../../docs/adr/0008-stock-reservation-concurrency.md) | `StockWriteRetry`, `CrossModuleTransaction`, `StockBalances` | Reservation Entry; BC locks the rows instead |
| An item remembers that it was posted, so its unit of measure is fixed | [0022](../../../docs/adr/0022-items-know-that-they-were-posted.md) | `ICatalogItems.FixUnitsOfMeasureAsync`, called by receipts and adjustments | the Base Unit of Measure cannot be changed once there are ledger entries |
| The browser gets a cookie and never a token; a change needs `X-CSRF: 1`; no CORS in `MiniErp.Web`, and no `GET` of the API changes anything | [0033](../../../docs/adr/0033-login-on-the-server.md) | `src/MiniErp.Web/` | none |
| The whole system starts in containers by one command, beside development and with its own volumes. The simulator is in the network of the API, because an API key may leave the computer only encrypted | [0034](../../../docs/adr/0034-the-whole-system-in-containers.md) | `compose.app.yaml`, `Dockerfile` | none |
| Every login to the UI asks for the password, so the session at Keycloak protects nothing and may outlive the one here | [0035](../../../docs/adr/0035-every-login-asks-for-the-password.md) | `LoginRegistration.UseKeycloak` in `src/MiniErp.Web/` | none |
| SEF is replaced by a simulator, a separate program reached only over HTTP | [0020](../../../docs/adr/0020-e-invoice-simulator.md) | `src/MiniErp.EInvoiceSimulator/` | none |
| Optimistic concurrency over HTTP (ETag / If-Match) | specification §7 | `Platform/Http/ConcurrencyHeaders.cs` | BC's "another user has modified the record" error |
| The API connects as `mini_erp_app`; a separate migrator migrates as the owner; privileges granted per table in migrations | [0012](../../../docs/adr/0012-database-roles-and-privileges.md) | `deploy/postgres/init/`, `src/MiniErp.Migrator/`, the `GrantApplicationRole` migrations | like a BC user whose permission set has Insert but not Modify or Delete on Item Ledger Entry, except that here the database enforces it |
| Modules call each other through separate contracts projects | [0011](../../../docs/adr/0011-module-contracts-projects.md) | `src/Modules/MiniErp.Catalog.Contracts/` (used by `Inventory/Receipts/`, `Adjustments/` and `Sales/Orders/`), `src/Modules/MiniErp.Inventory.Contracts/` (used by `Sales/Orders/` and `Sales/Shipments/`), `src/Modules/MiniErp.Sales.Contracts/` (used by `Invoicing/Invoices/` and `CreditMemos/`), `src/Modules/MiniErp.Invoicing.Contracts/` (used by `Sales/Shipments/`) | like calling another extension's public codeunit through an interface |
| One transaction across modules, with the retry of ADR-0008 | [0013](../../../docs/adr/0013-cross-module-transactions.md) | `Platform/Database/CrossModuleTransaction.cs`; used by every state-changing `POST`, and by changing and removing an order line (the list is in `CLAUDE.md`) | everything between two Commits is one transaction, whichever codeunit wrote it |
| A release locks the customer, warehouse and items it checks | [0014](../../../docs/adr/0014-shared-row-locks-for-blocked-checks.md) | `FindAndLockAsync` in `Catalog/Items/CatalogItems.cs` and `Inventory/Warehouses/InventoryWarehouses.cs`; `SalesOrderActionEndpoints.LockAndFindBlockerAsync` | like `LockTable` before a `Get`, but shared: readers with the same lock do not wait for each other |
| Idempotency keys saved in the transaction of the work | [0015](../../../docs/adr/0015-idempotency-keys.md) | `Platform/Idempotency/`; used by every state-changing `POST` | no equivalent in BC |
| An operation with more than one write uses that transaction; the order's row is saved before its lines | [0016](../../../docs/adr/0016-shared-transaction-for-several-writes.md) | `Sales/Orders/SalesOrderLineEndpoints.ChangeOrderAsync`, `SalesOrder.Touch` | lock the header before the lines (`LockTable`), the same order in every codeunit |
| The invoice PDF is made on request from an HTML layout, never stored | [0017](../../../docs/adr/0017-invoice-pdf-from-an-html-layout.md) | `src/Modules/MiniErp.Invoicing/Invoices/Pdf/`, `Platform/Printing/HtmlToPdf.cs` | a report prints the posted document with the layout chosen now |
| Invoices are printed with the company's current logo and main bank account, not copies | [0018](../../../docs/adr/0018-invoices-print-the-current-logo-and-main-bank-account.md) | `Platform/Companies/OwnCompany.cs` | Company Information (picture), Company Bank Account Code |
| E-invoices are submitted by an outbox message; the kind of answer decides whether the request is repeated; the API key is encrypted | [0021](../../../docs/adr/0021-e-invoice-submission.md) | `Invoicing/EInvoicing/` | E-Document |
| While SEF answers nobody nothing is sent and no attempt counts | [0023](../../../docs/adr/0023-sending-stops-while-sef-does-not-answer.md) | `Invoicing/EInvoicing/SefCircuit.cs`, `Platform/Outbox/` | none |
| Buyers' decisions are read once a day, by a message that leaves the next one | [0024](../../../docs/adr/0024-buyer-decisions-are-read-once-a-day.md) | `Invoicing/EInvoicing/ReadStatusChangesHandler.cs` | none |
| Credit memos correct a posted invoice, by quantity or by price; the state of the e-invoice decides what is allowed | [0025](../../../docs/adr/0025-credit-memos-correct-a-posted-invoice.md) | `Invoicing/CreditMemos/` (`CreditableLine`, `CreditMemoEndpoints.PostAsync`) | none |
| SEF learns of a credit memo as a cancellation or a credit note; submissions of both kinds of document are in one table; credited goods wait for SEF | [0026](../../../docs/adr/0026-corrections-at-sef.md) | `Invoicing/EInvoicing/` (`EInvoiceKind`, `SubmitEInvoiceHandler`, `CreditMemoEInvoiceEndpoints`) | none |
| Goods of a shipment come back by quantity, with a document of their own; the order decides whether they are reserved again | [0027](../../../docs/adr/0027-shipments-are-reversed-by-quantity.md) | `Sales/Shipments/ShipmentReversalEndpoints.cs`, `SalesOrder.Reverse`, `Invoicing/Invoices/InvoicedShipments.cs` | Undo Shipment, which takes back whole lines only |
| A message keeps the span that left it, so one trace covers the request, the outbox and SEF; metrics carry no tenant. New background work starts a span, or its database commands are not traced | [0028](../../../docs/adr/0028-traces-continue-through-the-outbox.md) | `Platform/Outbox/OutboxProcessor.cs`, `Platform/Telemetry.cs`, `ObservabilityRegistration.cs` of the API, of `MiniErp.Web` and of the simulator | none |
| Work after a commit goes through an outbox; messages are leased, and one class reads them for every tenant | [0005](../../../docs/adr/0005-transactional-outbox.md), [0019](../../../docs/adr/0019-outbox-messages-are-leased.md) | `Platform/Outbox/` | Job Queue and Job Queue Entry |
| Triggers record every change with its user and both values, also one made past the application | [0030](../../../docs/adr/0030-the-database-records-changes.md) | `Platform/Auditing/`, `Platform/Database/DatabaseSession.cs`, the `AuditTrail` migrations | Change Log |
| PostgreSQL shows a connection only the rows of its tenant; work for every tenant goes through functions of the owner | [0031](../../../docs/adr/0031-row-level-security.md) | `Platform/Database/DatabaseSession.cs`, the `RowLevelSecurity` migrations | a security filter, enforced by the database |
| Every user has a rate limit of their own; requests without a valid token share the one of their address | [0029](../../../docs/adr/0029-rate-limit-per-user.md) | `Platform/Security/RateLimits.cs` | none |
| Free dependencies only | [0007](../../../docs/adr/0007-free-dependencies-only.md) | `Directory.Packages.props` | see mini-erp-change-control |

## 2. Invariants and their proofs

Each row is something a change must not break. "Proof" is the test to run and to keep
green; if you change the code in the middle column, run that test and do a planted-bug
check (mini-erp-change-control §6).

| # | Invariant | Enforced by | Proof (test) |
|---|---|---|---|
| I1 | A module never references another module's project. | Project references; nothing else stops it at compile time | `ModuleBoundaryTests.Module_does_not_depend_on_another_module` |
| I2 | Platform references no module. | same | `ModuleBoundaryTests.Platform_does_not_depend_on_any_module` |
| I3 | A module's only public types are `<Name>Module` and EF's generated `MiniErp.<Name>.Migrations` classes; what other modules use lives in a separate contracts project (I15). | `internal` on everything else | `ModuleBoundaryTests.Module_exposes_only_its_registration_class_and_migrations` |
| I4 | In a request the tenant comes only from the token's `tenant_id` claim; in the background, only from the outbox message. | `CurrentTenantContext`: with an `HttpContext` it reads `User.FindTenantId()` and nothing else, without one `MessageTenant`, which only `OutboxProcessor` sets; no code reads a tenant from route, header or body | `AuthenticationTests` (missing, non-GUID and empty tenant answer 403), `BR24_a_message_is_processed_once_and_for_its_own_tenant` |
| I5 | Every query on an `ITenantOwned` entity returns only the current tenant's rows. | `ModuleDbContext.OnModelCreating` (sealed) adds the filter to every `ITenantOwned` type | `TenantIsolationTests.BR13_queries_return_only_the_current_tenants_rows`; `Every_entity_of_every_module_is_tenant_owned` (no entity is left out) |
| I6 | An insert gets the current tenant; an insert, update or delete of another tenant's row throws `CrossTenantWriteException`, even after `IgnoreQueryFilters()`. | `TenantSaveChangesInterceptor`, attached by `AddModuleDbContext<T>()` | `TenantIsolationTests.BR13_insert...`, `BR13_inserting_a_row_for_another_tenant_is_refused`, `BR13_changing...`, `BR13_deleting...` |
| I7 | Another tenant's id answers 404, never 403 (BR-13). | Follows from I5: the filtered query finds nothing | `BR13_another_tenants_item_is_not_found_on_any_endpoint`, `BR13_another_tenants_customer_is_not_found_on_any_endpoint`, `BR13_another_tenants_warehouse_is_not_found_on_any_endpoint`, `BR13_another_tenants_order_is_not_found_on_any_endpoint_and_not_listed`; one like them for every other resource (mini-erp-testing-and-qa §6) |
| I8 | Every endpoint needs an authenticated user with a valid tenant unless it calls `AllowAnonymous()`. | `FallbackPolicy` in `SecurityRegistration` | `AuthenticationTests.Request_without_token_answers_401_as_problem_details`, `Token_without_tenant_answers_403` |
| I9 | Who may do what is decided only in `RolePermissions`, and matches specification §2. | Endpoints call `.RequireAuthorization(Permissions.X)`, never check a role | `PermissionMatrixTests` (the expected matrix is written out in the test on purpose); `EndpointPermissionTests` (every endpoint names a permission or is a listed exception) |
| I10 | A number from `INumberSeriesService.NextAsync` is never handed out twice, per tenant and series. | One `INSERT ... ON CONFLICT DO UPDATE ... RETURNING` statement | `NumberSeriesTests.BR09_parallel_requests_never_get_the_same_number` (50 parallel calls) |
| I11 | An update based on a stale version does not overwrite a newer one. | `If-Match` compared with `Version`, then EF adds `WHERE xmin = ...` to the `UPDATE` | `Update_with_a_stale_etag_answers_412_and_keeps_the_other_change` (items), `Update_with_a_stale_etag_answers_412_and_without_one_428` (customers) |
| I12 | Items, customers and warehouses cannot be deleted through the API; they are blocked instead. BR-12 forbids deleting an item or warehouse with ledger entries; deleting one without them is allowed by the rule but not built. | No `DELETE` endpoint is mapped | `BR12_items_cannot_be_deleted`, `BR12_warehouses_cannot_be_deleted`, `Customers_cannot_be_deleted` (405) |
| I13 | The API starts and reports "not ready" while PostgreSQL is down. | `/health/ready` runs `DatabaseHealthCheck`; the API never migrates | `HostingTests.Readiness_probe_answers_503_when_postgres_is_unreachable_while_liveness_stays_healthy` |
| I14 | Errors leave the API as RFC 9457 Problem Details. | `AddProblemDetails`, `UseExceptionHandler`, `UseStatusCodePages` in `Program.cs` | `HostingTests.Unknown_route_answers_404_as_problem_details` |
| I15 | A contracts project holds only public interfaces and records, and references no module, no other contracts project and no EF Core; a module may reference another module only through it (ADR-0011). | Separate `MiniErp.<Name>.Contracts` projects | `ModuleBoundaryTests.Contracts_project_depends_on_no_module_no_other_contracts_and_no_ef_core`, `Contracts_project_holds_only_public_interfaces_and_records` |
| I16 | The API connects as `mini_erp_app`, which cannot change the schema and may only read and insert the ledger and posted documents; every table's privileges are exactly the listed ones (ADR-0012, BR-01, BR-06). | The init script, the `GrantApplicationRole` migrations, the API's connection string | `DatabasePrivilegeTests` (every non-system schema and table, including `BR01_the_database_refuses_to_update_or_delete_ledger_entries` and `The_application_role_has_exactly_the_expected_table_privileges`) |
| I17 | `OnHand` never goes below zero (BR-03): a document that would take more than is available is refused whole. | `StockBalances.ApplyAsync` returns the shortages from the balances read inside `StockWriteRetry` (so a race is decided on fresh rows); a shipment takes only reserved stock: `StockShipments.PostAsync` throws for a line above its reservation before `StockBalances.ShipReservedAsync` lowers `OnHand` and `Reserved` together; the check constraint `ck_inventory_balances_on_hand_not_negative` as the database's own guard | `BR03_parallel_negative_adjustments_never_take_the_stock_below_zero`, `BR03_a_negative_adjustment_larger_than_the_available_stock_answers_409_and_posts_nothing`, `BR03_the_database_refuses_a_negative_balance`, `BR04_inventory_refuses_to_ship_more_than_is_reserved`, `BR02_BR03_parallel_shipments_and_releases_of_the_same_items_keep_the_balances_exact` |
| I18 | `Available` never goes below zero (BR-02), and `Reserved` equals the sum of the reservations. | `StockBalances.ReserveAsync` decides on balances read inside the transaction; `ShipReservedAsync` lowers `OnHand` and `Reserved` by the same quantity as the reservation; `xmin` and the retry in `CrossModuleTransaction`; the check constraint `ck_inventory_balances_reserved_within_on_hand` | `BR02_parallel_releases_never_make_available_negative` (20 releases, stock for 8), `BR02_parallel_releases_of_one_order_reserve_it_once`, `BR02_parallel_releases_reopens_and_cancels_keep_the_balances_exact`, `BR02_BR03_parallel_shipments_and_releases_of_the_same_items_keep_the_balances_exact`, `BR02_the_database_refuses_to_reserve_more_than_is_on_hand_or_less_than_nothing` |
| I19 | An operation across modules is committed whole or not at all (ADR-0013). | `CrossModuleTransaction`: one connection and one transaction for every DbContext that joined | `CrossModuleTransactionTests`, `BR02_a_release_that_lacks_stock_on_any_line_reserves_nothing_and_names_the_short_lines` |
| I20 | No release is committed after a block of its customer, item or warehouse was committed (ADR-0014). | `SELECT ... FOR SHARE` on the three inside the release's transaction | `BR11_BR17_a_release_waits_for_a_block_in_progress_and_then_refuses`, `BR11_BR17_a_block_waits_for_a_release_in_progress`, `A_release_does_not_wait_for_another_release_of_the_same_customer_item_and_warehouse` |
| I21 | No shipment is committed after a block of its customer was committed (ADR-0014). | The same lock on the customer (`CustomerLock`) inside the shipment's transaction | `BR11_a_shipment_waits_for_a_block_of_the_customer_in_progress_and_then_refuses`, `BR11_a_block_of_the_customer_waits_for_a_shipment_in_progress` |
| I22 | A stored idempotency key exists exactly when its work was committed (BR-14, ADR-0015). | `IdempotentResponse.StoreAsync` joins the transaction of the work and is its last step; the application role cannot change a record | `BR14_the_key_and_the_posting_are_saved_together_or_not_at_all`, `BR14_parallel_requests_with_one_key_post_once_and_all_get_the_same_answer` |
| I23 | Every operation on a sales order takes the order's row before its lines, so two of them never hold what the other waits for (a deadlock). | `SalesOrder.Touch` is saved first: `ChangeOrderAsync` for lines, `GiveStockBackAsync`, `ShipmentEndpoints.PostAsync`, `ShipmentReversalEndpoints.PostAsync`, `SalesOrderInvoicing.TryInvoiceAsync` and `TryLockForCreditAsync`. A release changes no lines | `A_line_change_waits_for_the_order_before_it_touches_the_line`, `BR16_the_second_of_a_shipment_and_a_closing_waits_for_the_first_and_answers_412` |
| I24 | A number from `IGaplessNumberSeries` exists exactly when its transaction was committed, so a year has no gaps; its format cannot change once the year has a number (BR-09). | The upsert runs in the caller's `CrossModuleTransaction` and holds the row; the format changes with an `UPDATE` whose condition is `LastNo == 0` | `BR09_parallel_postings_of_which_some_fail_leave_no_gap_and_no_duplicate`, `BR09_a_posting_that_is_rolled_back_gives_its_number_back`, `BR09_a_format_change_waits_for_the_years_first_posting`; with real invoices `BR09_parallel_postings_of_which_some_are_rolled_back_leave_no_gap` |
| I25 | An order line is never invoiced above what was shipped, and an invoice exists exactly when its quantities are recorded on the order (BR-05). | Invoicing leads one `CrossModuleTransaction`; `ISalesOrderInvoicing.TryInvoiceAsync` compares the order's version again inside it; a check constraint on `sales_order_lines` | `BR05_parallel_invoices_of_one_order_charge_it_once`, `BR05_the_database_refuses_to_invoice_more_than_was_shipped_or_less_than_nothing` |
| I26 | An outbox message exists exactly when its work was committed, and no two dispatchers process it at the same time (BR-24, ADR-0019). | `IOutbox.AddAsync` joins the transaction of the work; `OutboxProcessor.ClaimAsync` leases with `FOR UPDATE SKIP LOCKED`; the end of an attempt compares the row version of its lease | `BR24_a_message_is_saved_with_the_work_or_not_at_all`, `BR24_parallel_dispatchers_never_process_the_same_message`, `BR24_an_attempt_that_ends_after_its_lease_does_not_overwrite_the_next_one` |
| I27 | A request to SEF that got no proper answer is repeated only with the same request id; only a refusal of the first request, or a person who confirms that SEF does not have the invoice, gives a new one (BR-27, ADR-0021, ADR-0023). | `EInvoiceSubmission.BecomeNewRequest`, called by `Start` and `StartAsNew`, is the only place that changes `RequestId`; `RequestMayHaveArrived` is committed before the request leaves; `SefClient` calls everything that is not an orderly answer `None`; the message carries the request id, and `xmin` lets one of two attempts save | `BR27_an_invoice_whose_answer_was_lost_is_repeated_and_SEF_has_it_once`, `BR27_a_refusal_after_a_lost_answer_does_not_give_a_new_request_id`, `BR27_that_a_request_may_have_arrived_is_saved_before_it_is_sent`, `BR27_the_kind_of_answer_decides_whether_the_request_is_repeated`, `BR27_two_people_who_start_one_invoice_at_once_start_it_once`, `BR27_finance_confirms_that_SEF_does_not_have_an_unanswered_invoice_and_it_is_sent_as_a_new_one`, `BR27_nobody_can_confirm_that_SEF_does_not_have_an_invoice_that_is_being_sent`, `BR27_nobody_can_confirm_that_SEF_does_not_have_an_invoice_right_after_a_request`, `BR27_a_request_that_never_left_does_not_keep_a_refused_invoice_from_being_corrected`, `BR27_a_request_that_never_left_does_not_make_an_earlier_lost_answer_forgotten`, `BR27_a_request_that_never_left_does_not_hide_one_sent_at_the_same_time` |
| I28 | An item with ledger entries is marked in Catalog, so its unit cannot change (BR-28, ADR-0022). A new kind of posting that can be the first one of an item must call `ICatalogItems.FixUnitsOfMeasureAsync`. | receipts and adjustments call it before they touch the balances; items are locked in the order of their ids | `BR28_an_item_keeps_its_unit_from_the_first_receipt_on_also_without_stock`, `BR28_a_positive_adjustment_fixes_the_unit_and_a_refused_one_does_not`, `BR28_items_are_locked_in_the_order_of_their_ids` |
| I29 | Credited goods are not invoiced again before SEF has the correction, nor what was shipped instead of them after they came back (BR-34, BR-35, ADR-0026, ADR-0027). A rejection or a cancellation at SEF that comes after that can still leave them on two invoices. A refused cancellation is decided by the status of the invoice, never by the refusal. | `EInvoiceSubmission.IsCorrectionOpen`, read in `InvoiceEndpoints.PostAsync` after Sales locked the order; `ShipmentAllocation.Free`; `SubmitEInvoiceHandler.FindOutWhetherCancelledAsync` | `BR34_a_credited_quantity_is_invoiced_again_only_when_SEF_has_the_correction`, `BR34_BR35_goods_shipped_instead_of_returned_ones_are_invoiced_only_when_SEF_has_the_correction`, `BR33_a_refused_cancellation_asks_SEF_whether_the_invoice_is_cancelled`, `BR33_a_cancellation_whose_answer_was_lost_is_found_out_by_the_status` |
| I30 | No more of a shipment comes back than it took out, and nothing that an invoice charges of it (BR-05, BR-35, ADR-0027). | `ShipmentReversalEndpoints.PostAsync` locks the order's row, then adds up the reversals and asks `IInvoicedShipments`; postings of invoices and credit memos take the same row. The check constraints on `sales_order_lines` guard only the order line, not the shipment | `BR35_no_more_comes_back_than_the_shipment_took_over_all_of_its_reversals`, `BR05_BR35_an_invoiced_shipment_comes_back_only_after_a_credit_memo`, `BR05_BR35_a_parallel_invoice_and_reversal_never_take_the_same_goods`, `BR35_parallel_reversals_of_one_shipment_bring_the_goods_back_once` |
| I31 | The application role reads and changes only rows of the tenant its connection works for, and gets an error when it works for none (BR-13, ADR-0031). | the policy `tenant_isolation` on every table; `DatabaseSession`, which closes a connection it could not tell its tenant and user | `RowLevelSecurityTests` |
| I32 | No token reaches the browser, and a change without `X-CSRF: 1` or without a session never reaches the API (ADR-0033). | `CsrfProtection`, `ApiForwarding` and the cookie of `LoginRegistration` in `src/MiniErp.Web/` | `WebLoginTests`, `WebSessionTests`, `WebTokenRenewalTests`; that no `GET` of the API changes anything has no test |

Run them all: `dotnet test`. Run the boundary tests alone:
`dotnet test --project tests/MiniErp.ArchitectureTests`.

## 3. How tenancy works, end to end

1. The token carries `tenant_id`. `MapInboundClaims = false` keeps claim names as the
   token has them.
2. In a request `CurrentTenantContext.TenantId` reads the claim from the current `HttpContext`. It
   **throws** when there is no tenant: that is a bug, because the fallback policy
   already refused such a request.
3. `ModuleDbContext` holds `ITenantContext` and exposes a private `CurrentTenantId`
   property. The query filter `entity.TenantId == CurrentTenantId` refers to that
   property, so EF Core sends the tenant as a query parameter. The model is built once
   and cached, yet every request filters by its own tenant.
4. `OnModelCreating` is `sealed`: a module configures its entities in
   `ConfigureModel`, and cannot forget the filter.
5. On save, the interceptor stamps `TenantId` on added rows whose tenant is empty, and
   refuses every other mismatch.
6. `DatabaseSession` tells every opened connection the tenant, and the policy of each table hides and refuses the
   rows of the others, whatever the SQL says (ADR-0031). A connection without a tenant gets an error.

Consequences you must respect:

- An entity is tenant-scoped **only if it implements `ITenantOwned`**. A new entity
  without it has no filter and no guard. Every unique index on a tenant-owned entity
  starts with `TenantId` (`(TenantId, Sku)`, `(TenantId, TaxId)`), except one that starts with
  the parent document's id (`(ReceiptId, LineNo)`, `(OrderId, ItemId)`), which already belongs to
  one tenant.
- **Raw SQL bypasses the filter and the interceptor**; only row-level security still guards it. The raw
  statements that touch tenant data today are `NumberSeriesService`, `GaplessNumberSeries` and the three `FOR SHARE`
  reads of ADR-0014 (`git grep -n "FromSql" -- src`); each passes `tenant_id` as a parameter. The exception is
  `OutboxProcessor`, which takes the next message and deletes old ones of every tenant on purpose, through two functions of the owner (ADR-0019, ADR-0031).
  Some migrations change tenant data, in every tenant on purpose: `CloseLinesOfCancelledOrders` and
  `VatOfStoredOrdersPerRate` in Sales, `DueDate` and `CreditMemosAtSef` in Invoicing, and `MarkItemsWithLedgerEntries` in Inventory, which
  writes to `catalog.items` (`git grep -n "UPDATE " -- "src/**/Migrations/*.cs"`).
  `AuditCleanUp` runs a function that deletes old audit entries of every tenant, on purpose (ADR-0030), and the triggers
  take the tenant from the changed row. The health check's `SELECT 1` touches none, and neither does what `DatabaseSession`
  sets on a connection. Any new raw SQL must do the same and say
  so in a comment.
- `IgnoreQueryFilters()` appears in `src/` only in `OutboxProcessor`, once (ADR-0019; check with
  `git grep -n "\.IgnoreQueryFilters()" -- src`).
- New raw SQL, `IgnoreQueryFilters()` or `AllowAnonymous()` in `src/` needs the maintainer's
  agreement before it is written: mini-erp-change-control §7.
- Code outside an HTTP request (a background job) has no `HttpContext`, so
  `ITenantContext.TenantId` throws unless the scope works on an outbox message: `OutboxProcessor` sets
  `MessageTenant` before it runs the handler (ADR-0003, ADR-0019).

## 4. How a request is authorized

`Program.cs` order: `UseLogScopeOfRequest` → `UseExceptionHandler` → `UseStatusCodePages` → `UseAuthentication`
→ `UseUserInLogs` → `UseRateLimiter` → `UseAuthorization` → `UseIdempotencyKeys` → endpoints. The log scope is first, so that the
entry about an unhandled exception is inside it; the user is added before the authorization, so that a refused
request is logged with its user. The rate limiter needs the user, and stands before the authorization so that
refused requests count too (ADR-0029).

- Too many requests of one user, or of one address without a valid token: **429**, also instead of a 401 or 403.
- No token, expired token, wrong audience, untrusted key: **401**.
- Valid token without a valid tenant, or without the permission: **403**.
- Valid token, permission granted, id belongs to another tenant: **404**.

Anonymous endpoints, complete list: `/health/live`, `/health/ready`, and in the
Development environment only `/openapi/v1.json` and `/scalar`.

Adding a permission touches four places: mini-erp-add-feature §7.

## 5. How modules are wired

- `Program.cs` calls `AddMiniErpDatabase`, `AddMiniErpSecurity`, then
  `Add<Name>Module()` for each module, then `MapPlatformEndpoints()` and
  `Map<Name>Module()`. The host has no business logic.
- `AddModuleDbContext<T>()` registers the context on the one shared `NpgsqlDataSource`
  (one connection pool), with snake_case names and the tenant interceptor, and records
  the type so `MigrateModuleDatabasesAsync` applies its migrations. Only `src/MiniErp.Migrator` (and `ApiFactory`, through the same
  `AddMiniErpMigrator`) calls it, on the owner's connection; a module added to the API must
  be added to `MigratorRegistration` too.
- Each context keeps its own `__ef_migrations_history` table in its own schema, so
  modules migrate independently.
- Platform has `InternalsVisibleTo("MiniErp.IntegrationTests")`; modules do not. A module may open its internals only to
  `MiniErp.UnitTests` (`ModuleBoundaryTests.Module_opens_its_internals_only_to_the_unit_tests`); today Sales does. Except for the rules those tests call directly, module
  behaviour is tested through HTTP.

### Cross-module calls (ADR-0011) and transactions (ADR-0013)

**Calls** go through a separate `MiniErp.<Name>.Contracts` project (ADR-0011, 2026-12-23).
The first one: Inventory's stock receipts ask Catalog for items through
`MiniErp.Catalog.Contracts.ICatalogItems` (one call for all lines). The implementation
(`Catalog/Items/CatalogItems.cs`) is internal, uses `CatalogDbContext`, and runs in the
caller's DI scope, so the tenant filter applies; a contract never takes a tenant id.
Architecture tests: a contracts project references no module, no other contracts project
and no EF Core, and holds only public interfaces and records.

**Transactions across modules** go through `CrossModuleTransaction` (ADR-0013, 2026-12-25).
Each module's DbContext takes its own connection from the shared `NpgsqlDataSource`, so two
contexts do not share a transaction by themselves; the component gives every context that
joins one connection and one transaction, and takes them back afterwards. It is the only
code in `src/` that opens a transaction. A connection that writes is opened by EF Core or by `DatabaseSession`,
which tells PostgreSQL the tenant and the user; otherwise every table answers with an error (ADR-0031). A contract's signature does not show that it needs
one: its doc comment says so, and `JoinAsync` throws outside one. The operations that use it
are listed in `CLAUDE.md`; the recipe is mini-erp-add-feature §7.

## 6. Decided but not built

A decision that is accepted before its code gets a row here, and is not described as existing.

| Topic | ADR | What is missing |
|---|---|---|
| The UI, built with Angular | [0032](../../../docs/adr/0032-angular-for-the-ui.md) | All of it: phase 4, step 7 (specification §8), which also says what is decided about its languages and tests |

### Open design questions

None today. Where the status of an e-invoice lives was decided on 2026-12-28: only in `EInvoiceSubmission`
(specification §4.4).

Decided:

1. The ETag of a document with lines (decided 2026-12-23, built 2026-12-25): one ETag for the
   whole order, the header row's `xmin`; every line change also changes the header
   (`SalesOrder.LinesChanged`), because the lines depend on each other (the total, the
   release). Proof: `Parallel_lines_under_one_etag_let_exactly_one_through`,
   `Parallel_changes_of_different_lines_under_one_etag_let_exactly_one_through`.
2. Cursor paging: the reference is
   `Sales/Orders/SalesOrderEndpoints.ListAsync`: newest first, the cursor is the id of the
   last row seen (UUIDv7 ids are ordered by creation time), one extra row tells whether a
   next page exists.
3. The cross-module transaction: ADR-0013 (2026-12-25).
4. Release, reopen, cancel, closing the remainder, posting a shipment, an invoice or a credit memo and reversing a shipment need `If-Match`, unlike block and unblock: the user
   releases, ships, invoices or credits the content they have seen.
5. A blocked customer stops the shipment of an order released before the block; a blocked item or
   warehouse does not (BR-11, BR-17). A shipment lists its lines and quantities; there is no "ship everything".
6. A posted shipment lives in Sales and keeps its own copy of the customer and the items; Inventory
   takes item and warehouse from the reservation (`IStockShipments`).

Answered on 2026-12-23: cross-module calls (ADR-0011); another tenant's or an unknown id
in a request body answers 400 naming the field, like an unknown one (stock
receipts); quantities are `numeric(18,3)`; `PostedBy` is the user name from the
token (`ClaimsPrincipal.Identity.Name`); a test reads module tables with raw SQL that
filters by tenant itself (`StockReceiptTests.ShouldReconcileAsync`).

Names that the documents fixed before phase 2 was built: error code `inventory.insufficient_stock`
(ADR-0008, specification §7); action routes `/release`, `/reopen`, `/cancel`, `/shipments`,
`/close-remainder` (all built) under `/api/sales/orders/{id}` (specification §7); the
series `SO` and `SHIP` already exist in `NumberSeriesCodes` (and `RCPT` for receipts, `ADJ` for adjustments).

## 7. Known weak points (2026-11-15)

Stated plainly, so nobody discovers them by surprise or claims the opposite.

1. **Boundaries are checked at the assembly level only.** The tests see project
   references and public types. They would not notice a module querying another
   module's schema with raw SQL.
2. **Block and unblock ignore the row version** (items, customers and, since 2026-12-23,
   warehouses, kept alike on purpose: a fix changes all three). `POST .../block` and `/unblock` return
   204 with no ETag and need no `If-Match`. Making a bank account the main one works the same way: the last
   request wins, and one main account remains (BR-21). Only `PUT`,
   removing the company's logo, adding or removing an order line, and releasing,
   reopening, cancelling, closing, shipping or invoicing an order, crediting an invoice and reversing a shipment are protected against lost updates.
   A block also does not stop an order or a stock receipt that is being created, or a line being
   added, at the same moment: the blocked flag is read before the save, without a lock. The result
   is the same as if it had been created just before the block. A release does lock (ADR-0014), and a shipment locks the customer.
3. **`CreateAsync` for items treats any unique violation as a duplicate SKU.** Correct
   while `items` has one unique index; a second one would produce a wrong message.
   Customers check the constraint name (`ix_customers_tenant_id_tax_id`), which in turn
   depends on the snake_case naming convention.
4. *(Resolved 2026-12-31 with `tests/MiniErp.UnitTests`.)* **There were no unit tests on the domain.** Places where documents say more
   than the code does are tracked in mini-erp-docs-and-writing §7.
5. *(Resolved 2026-12-23 by ADR-0012: the migrator is the separate step; the API never
   migrates.)* **Migrations run at start-up in Development only.** `Program.cs` said other
   environments apply them "as a separate deployment step"; that step does not exist,
   because there is no deployment.
6. **Number-series endpoints have no ETag.** Two admins changing a format at once: the
   last write wins.
7. *(Resolved 2026-12-24 by the ruleset `Protect main`; what it does not check:
   mini-erp-change-control.)* **`main` was not protected on GitHub.**
8. *(Resolved 2026-12-31 with the load test: `DatabaseRegistration.MaxPoolSize`.)* **The API's connection pool
   could ask for more connections than PostgreSQL accepts**, and under load requests failed with `53300`. The limit
   is for one copy of the API: with more than three, their sum is above what PostgreSQL accepts (100), and the limit has to be set lower.
9. **E-invoices leave one after another**, about 3 a second in the load test, while 40 invoices a second were posted
   (load/README.md, ADR-0019). None is lost, but after a busy hour they are late. Kept on purpose
   (2026-12-31): it is over 10,000 an hour, and another copy of the API adds a dispatcher.
10. *(Resolved 2026-12-31 with ADR-0031: `DatabaseSession` closes it.)* **A connection whose user could not be set stayed open**, and
   a second attempt with the same DbContext would have been recorded as made past the application.

Fixing any of these is a normal change through change control, not a silent cleanup.

## When NOT to use this skill

| You need | Use |
|---|---|
| Steps to add a feature, endpoint, entity, migration or permission | mini-erp-add-feature |
| How to write or run a test | mini-erp-testing-and-qa |
| Settings, ports, connection strings | mini-erp-config-and-flags |
| Starting the stack, getting a token | mini-erp-build-and-run |
| Writing an ADR for a new decision | mini-erp-docs-and-writing |

## Provenance and maintenance

Written 2026-11-15 from the ADRs, `src/MiniErp.Platform`, the implemented modules and the
test suite; updated 2026-12-30. Re-verify what may drift:

```bash
dotnet test --project tests/MiniErp.ArchitectureTests            # I1-I3
dotnet test --project tests/MiniErp.IntegrationTests --filter-method "*BR13*"   # I5-I7
git grep -n "\.IgnoreQueryFilters()" -- src                       # expect one, in OutboxProcessor.cs
git grep -n "\.AllowAnonymous()" -- src                         # expect HealthEndpoints.cs and Program.cs only
git grep -l "ITenantOwned" -- src                                # every tenant-scoped entity (plus Platform/Database)
git grep -n "IOutboxHandler" -- src/Modules               # expect SubmitEInvoiceHandler.cs, CheckEInvoiceStatusHandler.cs and ReadStatusChangesHandler.cs
git grep -n "BeginTransaction\|UseTransaction" -- src            # expect CrossModuleTransaction.cs only
ls docs/adr/                                                     # a new ADR may change §1 or §6
```
