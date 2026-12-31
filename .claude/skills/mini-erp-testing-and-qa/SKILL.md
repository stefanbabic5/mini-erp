---
name: mini-erp-testing-and-qa
description: >
  The test suite of mini-erp and what counts as evidence in this project. Load this
  when writing or changing any test; when deciding which tests a new endpoint,
  entity, document with a lifecycle, permission, business rule (BR-xx) or Platform
  change needs; when a test fails and you need to know what it protects; when using
  ApiFactory, TestTokens, TenantScope, Testcontainers, PermissionMatrixTests or the
  architecture tests' Modules.cs; when writing a cross-tenant (BR-13) test, an ETag /
  If-Match test, a validation theory or a parallel concurrency test (BR-02, BR-09);
  when asked "is this proven" or "which test covers BR-xx"; and before reporting test results. Covers the three test projects, the
  fixtures, naming rules, the required test set with code templates, the standard
  for a concurrency proof, and which rules have a test today. Commands to run tests:
  mini-erp-build-and-run. The planted-bug procedure and PR reporting:
  mini-erp-change-control.
---

# mini-erp testing and QA

What a test must look like in **mini-erp**, and what may be called "proven". The
governing rule is working agreement 4 in `CLAUDE.md`: **evidence over claims**. Nothing
works until a run shows it; results are reported as they are; the database is never
mocked.

A full run takes about a minute and a half with Docker running (2026-12-30). No document states how many
tests there are; `dotnet test` prints it.

Terms, defined once:

- **Integration test**: the real API hosted in memory (`WebApplicationFactory`), talking
  to a real PostgreSQL that Testcontainers starts in Docker.
- **Fixture**: an object the test framework creates once and hands to test classes.
- **DI scope**: one set of per-request services (a DbContext, the tenant context). The
  API creates one per HTTP request.
- **`[Fact]`**: one test. **`[Theory]`**: one test method run once per data row
  (`[InlineData]` or `[MemberData]`); each row counts as a test in the run total.
- **Cross-tenant test**: a test where tenant B tries to reach tenant A's data (BR-13).
- **Planted-bug check**: breaking the code on purpose to see the tests fail
  (mini-erp-change-control §6).

## 1. The three test projects

| Project | What it checks | Needs Docker |
|---|---|---|
| `tests/MiniErp.ArchitectureTests` | module boundaries (ADR-0001) and contracts projects (ADR-0011) by reflection over the compiled assemblies: `ModuleBoundaryTests`, with the lists of modules, contracts and host programs in `Modules.cs`; also that no project shares code with the e-invoice simulator (ADR-0020), and that the demo data program and `MiniErp.Web` know the rest only over HTTP | no |
| `tests/MiniErp.UnitTests` | rules that need no database, called directly: the status a sales order gets from every action (`SalesOrderStatusTests`), rounding and VAT per rate (`VatTests`), the check digit of a PIB (`SerbianCompanyIdsTests`), when a session of the UI ends (`SessionTests`) | no |
| `tests/MiniErp.IntegrationTests` | everything else, through HTTP or through the real DI container | yes |

**Add a unit test wherever a rule can be decided from its input alone**: a calculation, a check of a format, the next
status. The many variants of one rule go there. It comes on top of the endpoint's tests of §4, which all stay: every
field rule and every transition still has its case through the endpoint, because `SalesOrder` sets the next status
without asking whether the action is allowed, which the endpoints decide. Do not split code or fake the database only
to get a unit test. Test what a caller sees (the status, the quantities, the amounts), not private steps, so that a
change of the code without a change of behaviour breaks no test. The first unit test of a module's internals needs
`InternalsVisibleTo` for `MiniErp.UnitTests` in the module's project file and a reference to the module in
`MiniErp.UnitTests.csproj`; a module opens its internals to no other project. Platform's internals need the same line.

Stack: xUnit v3 on Microsoft.Testing.Platform, Shouldly for assertions. Not allowed:
FluentAssertions v8+ (commercial licence, ADR-0007), an in-memory or mocked database.

Run commands and filters: mini-erp-build-and-run §5.

## 2. The fixtures

All are in `tests/MiniErp.IntegrationTests/`.

| Type | Use it for | Key members |
|---|---|---|
| `ApiFactory` | every integration test; received through the class's primary constructor | `CreateClientFor(tenantId, roles...)`, `CreateClientWithToken(token)`, `CreateClient()` (no token), `Services` |
| `TestTokens` | tokens shaped like Keycloak's, signed with a key only the test host trusts | `For(tenantId, roles...)`, `Create(...)` for negative cases (no tenant, other audience, expired, untrusted key), `Principal(tenantId, roles...)`, `TenantAlfa`, `TenantBeta` |
| `TenantScope` | tests that call a service or a DbContext directly instead of HTTP | `await using var scope = TenantScope.For(api, tenantId);` then `scope.Get<T>()` |
| `SimulatorFactory` | the e-invoice simulator in memory, with a clock and a random seed from the test | it never fails and nobody decides, unless a setting says so |
| `WebHostUnderTest` | `MiniErp.Web` in memory (ADR-0033), between `StandInKeycloak` and `StandInApi`, two small real servers | `LoggedInBrowserAsync()`, `LogInAsync(browser)`, `Clock`; `BrowserCookies` instead of the CookieContainer of .NET, which drops the cookies of a login |
| `FixedTimeProvider`, `MovingTimeProvider` | a clock that stands still, or that the test moves | `Now` |

How they work, so failures make sense:

- `ApiFactory` is an **assembly fixture**: one PostgreSQL container
  (`postgres:18.7-alpine`) and one API host for the whole run. The container runs the
  same init script as `compose.yaml` (`deploy/postgres/init/`, which creates
  `mini_erp_app` and the database of the e-invoice simulator, whose tests, `EInvoiceSimulatorTests`,
  start their own simulator); `ApiFactory` then applies every module's migrations as the owner
  through `MigratorRegistration.AddMiniErpMigrator`, and only then starts the API,
  connected as `mini_erp_app` (ADR-0012). The API's `NpgsqlDataSource` in `api.Services`
  therefore has the application role's privileges: a test's raw SQL can read, but cannot
  update or delete the ledger or posted documents. It also needs a tenant, or every table answers with an
  error (ADR-0031): open the connection with `api.OpenConnectionForAsync(tenant, Ct)`.
- All tests share that one database, except a test of a migration that changes existing rows: it creates
  its own database in the same container and migrates it step by step as the owner
  (`SalesMigrationTests`, `InvoicingMigrationTests`, with `GaplessNumberSeriesTests` for number series, with `ApiFactory.CreateMigratorServices`). Isolation between tests comes from **tenants**:
  every test uses `Guid.NewGuid()` as its tenant, so it never sees another test's rows.
- The tests run in parallel and share one connection pool. `ApiFactory` keeps it below what PostgreSQL
  accepts (`MaxPoolSize`), so they wait for a connection instead of failing with `53300`
  (`More_parallel_work_than_the_database_has_connections_waits_for_a_free_one`). Running the suite in
  separate groups gives each its own database and hides such a problem: before a PR run it whole, as CI does.
- Keycloak is never contacted. The API validates tokens exactly as in production, only
  against the test issuer and key.
- `TenantScope` creates a DI scope and puts a fake `HttpContext` with the tenant's
  principal into `IHttpContextAccessor`, so `ITenantContext` works as in a request.
  Each scope has its own DbContext and connection.

## 3. Conventions

- One test class per feature, at `tests/MiniErp.IntegrationTests/<Module>/<Entity>EndpointTests.cs`;
  Platform tests sit in the project root.
- `public class XTests(ApiFactory api)`: no base class, no shared mutable state.
- **A fresh tenant per test**: `var tenant = Guid.NewGuid();`. Use `TestTokens.TenantAlfa`
  only where data is not written.
- Roles are the strings `"Admin"`, `"Sales"`, `"Warehouse"`, `"Finance"`.
- Test names are sentences in snake_case that state the behaviour:
  `Update_with_a_stale_etag_answers_412_and_keeps_the_other_change`.
- **A test that proves a business rule starts with the rule id without the dash**:
  `BR13_...`, `BR15_...`. The id comes from specification §6. Do not put an id on a test
  that does not prove that rule.
- Every async call gets `TestContext.Current.CancellationToken` (most endpoint test
  classes shorten it with
  `private static CancellationToken Ct => TestContext.Current.CancellationToken;`).
- Response shapes are records **declared inside the test class** (`internal` or
  `private`), not the module's internal types. The test then checks the JSON contract a client sees (enum as
  `"Standard"`, property names), and modules stay closed to the test project.
- Request bodies are anonymous objects (`new { sku, name, unitPrice, vatRate, unitOfMeasureId }`), which
  also lets a test omit a field.
- Small private helpers at the bottom of the class: `NewItem(...)`, `CreateAsync(...)`,
  `CreateWithETagAsync(...)`, `PutAsync(client, id, etag, body)`.
- Assertions with Shouldly: `ShouldBe`, `ShouldBeEmpty`, `ShouldHaveSingleItem`,
  `ShouldBeUnique`, `Should.ThrowAsync<T>`.

## 4. The required test set for a feature

For an entity with the standard endpoints (list, get, create, update, actions), write
at least these. `Catalog/ItemEndpointTests.cs` is the reference; names below are from
it.

| # | Proves | Reference test |
|---|---|---|
| 1 | create returns 201, `Location`, `ETag`, the body; reading it back gives the same | `Warehouse_creates_an_item_and_reads_it_back` |
| 2 | every role that should read, can (theory over roles) | `Every_role_can_read_the_catalog` |
| 3 | roles without the write permission get **403 on the write endpoints** (the reference tries create, update and block; include unblock and every new action) | `Roles_without_catalog_write_cannot_change_items` |
| 4 | each business conflict answers 409 with its `code` | `Duplicate_sku_in_the_same_tenant_answers_409` |
| 5 | uniqueness is per tenant: the same value in another tenant is allowed | `BR13_the_same_sku_in_another_tenant_is_allowed` |
| 6 | each validation rule answers 400 naming the field (one `[MemberData]` theory) | `Invalid_item_answers_400_naming_the_field` |
| 7 | update with the current ETag succeeds and returns a new ETag | `Update_with_the_current_etag_changes_the_item_and_its_etag` |
| 8 | update with a stale ETag answers 412 **and the first change is still there** | `Update_with_a_stale_etag_answers_412_and_keeps_the_other_change` |
| 9 | update without `If-Match` answers 428 | `Update_without_if_match_answers_428` |
| 10 | each action changes what it should | `BR11_block_and_unblock_change_the_flag` |
| 11 | `DELETE` answers 405 | `BR12_items_cannot_be_deleted` |
| 12 | list ordering, paging and search | `List_is_ordered_by_sku_searchable_and_paged` |
| 13 | **the cross-tenant test** | `BR13_another_tenants_item_is_not_found_on_any_endpoint` |

A new permission also needs its rows in `PermissionMatrixTests.Matrix` (all four
places: mini-erp-add-feature §7). A new module needs an entry in
`tests/MiniErp.ArchitectureTests/Modules.cs` (`Modules.All`) and a project reference in
that test project.

### A document with a lifecycle (phase 2: sales orders)

The table above is shaped by master data. These rows come from specification §5 and §6
and are what a sales order must prove. `Sales/SalesOrderTests.cs` proves the header's part
(the customer copy, a blocked customer, another tenant's ids) and `Sales/SalesOrderLineTests.cs`
the lines of a draft; `Sales/SalesOrderReleaseTests.cs` proves the release and
`Sales/SalesOrderReopenCancelTests.cs` reopen and cancel; `Sales/ShipmentTests.cs` proves shipments and
`Sales/SalesOrderCloseRemainderTests.cs` closing the remainder; `Sales/ShipmentReversalTests.cs` goods that come back. All use `SalesOrderTestData`:

| Proves | Rule |
|---|---|
| each allowed transition changes the status and has its side effect (release reserves, reopen, cancel and closing the remainder remove reservations, a shipment lowers the stock and the reservation) | specification §5 |
| each refused transition answers 409 with a `code` and changes nothing (reopen after a shipment, cancel after a shipment) | specification §5 |
| a released order's lines cannot be edited | BR-07 |
| price, VAT rate, item name and customer data on the document do not change when the catalog or customer changes later | BR-08 |
| a blocked item cannot be added; a draft with a blocked customer, item or warehouse is not released; a blocked customer stops a shipment, a blocked item or warehouse does not | BR-11, BR-17 |
| a release that lacks stock on any line reserves nothing and names the short lines | specification §5 |
| the parallel release test and the ledger reconciliation | BR-02, §5 below |
| another tenant's ids in the route, **and in the request body** (`customerId`, `itemId`, `warehouseId`) | BR-13; an id in the body answers 400 on its field, the same as an unknown one (`BR13_another_tenants_customer_or_warehouse_answers_400_like_an_unknown_one`) |

### Templates for the validation theory and the stale ETag

Condensed from `ItemEndpointTests.cs`; `Url` is the class's `private const string Url`,
`NewUpdate()`, `CreateWithETagAsync` and `PutAsync` are its private helpers, `Item` and
`ItemPage` its response records.

```csharp
public static TheoryData<string, object> InvalidItems => new()
{
    { "sku", new { sku = "-STARTS-WITH-DASH", name = "X", unitPrice = 1m, vatRate = "Standard" } },
    { "unitPrice", new { sku = "OK-1", name = "X", vatRate = "Standard" } },   // field left out
};

[Theory]
[MemberData(nameof(InvalidItems))]
public async Task Invalid_item_answers_400_naming_the_field(string field, object body)
{
    using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

    var response = await admin.PostAsJsonAsync(Url, body, Ct);

    response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
}

[Fact]
public async Task Update_with_a_stale_etag_answers_412_and_keeps_the_other_change()
{
    var tenant = Guid.NewGuid();
    var (item, staleETag) = await CreateWithETagAsync(tenant, "RACE-1");
    using var warehouse = api.CreateClientFor(tenant, "Warehouse");

    (await PutAsync(warehouse, item.Id, staleETag, new { name = "First change", unitPrice = 1m, vatRate = "Standard", unitOfMeasureId = item.UnitOfMeasureId }))
        .StatusCode.ShouldBe(HttpStatusCode.OK);

    var response = await PutAsync(warehouse, item.Id, staleETag, new { name = "Lost update", unitPrice = 2m, vatRate = "Standard", unitOfMeasureId = item.UnitOfMeasureId });

    response.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
    (await warehouse.GetFromJsonAsync<Item>($"{Url}/{item.Id}", Ct))!.Name.ShouldBe("First change");
}
```

The second assertion of the ETag test is the point: the first change is still there.

### The cross-tenant test (BR-13)

One per tenant-scoped entity. It must try **every** endpoint that takes an id, the
list, and then check the owner's data is untouched (condensed from the reference):

```csharp
[Fact]
public async Task BR13_another_tenants_item_is_not_found_on_any_endpoint()
{
    var owner = Guid.NewGuid();
    var (item, etag) = await CreateWithETagAsync(owner, "SECRET-1");
    using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

    (await intruder.GetAsync($"{Url}/{item.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    (await PutAsync(intruder, item.Id, etag, NewUpdate())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    (await intruder.PostAsync($"{Url}/{item.Id}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    (await intruder.PostAsync($"{Url}/{item.Id}/unblock", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

    var list = await intruder.GetFromJsonAsync<ItemPage>($"{Url}?search=SECRET", Ct);
    list!.Items.ShouldBeEmpty();
    list.Total.ShouldBe(0);

    using var ownerClient = api.CreateClientFor(owner, "Admin");
    (await ownerClient.GetFromJsonAsync<Item>($"{Url}/{item.Id}", Ct)).ShouldBe(item);
}
```

Rules: the intruder is an `Admin` (so a 404 cannot be a hidden 403); the intruder sends
a **valid** ETag on `PUT` (so the 404 is not a 412 or 428); **when you add an endpoint
to the entity, add a line here.**

### A test below HTTP

Use `TenantScope` when the behaviour has no endpoint or when you must reach past the
API (as `TenantIsolationTests` does to prove the write guard):

```csharp
await using var scope = TenantScope.For(api, Guid.NewGuid());
var series = scope.Get<INumberSeriesService>();
var first = await series.NextAsync(NumberSeriesCodes.Customer, TestContext.Current.CancellationToken);
first.ShouldBe("CUST-00001");
```

Only the internals of Platform, of the e-invoice simulator, of the demo data program and of `MiniErp.Web` are visible to the test project (`InternalsVisibleTo` in
their project files). A module's internal types are not: a module may open them only to `MiniErp.UnitTests` (§1), and an
architecture test checks it.

## 5. The standard for a concurrency proof

"It is correct under concurrency" may be said only when a **parallel test on real
PostgreSQL** shows it (working agreement 4; BR-02 and BR-09 are named explicitly).
Reasoning, a code review or a single-threaded test is not proof.

The existing example, `NumberSeriesTests.BR09_parallel_requests_never_get_the_same_number`
(condensed; `Task.WhenAll` starts all tasks and waits for every one):

```csharp
const int requests = 50;
var tenant = Guid.NewGuid();

var numbers = await Task.WhenAll(Enumerable.Range(0, requests).Select(async _ =>
{
    await using var scope = TenantScope.For(api, tenant);   // own scope = own connection
    return await scope.Get<INumberSeriesService>().NextAsync(NumberSeriesCodes.Shipment, Ct);
}));

numbers.ShouldBeUnique();
numbers.Order(StringComparer.Ordinal).ShouldBe(Enumerable.Range(1, requests).Select(n => $"SHIP-{n:D5}"));
```

What makes it a proof, and what a new parallel test must also do:

1. **Real parallelism**: every task has its own scope (or its own `HttpClient` call),
   so each uses its own database connection. One shared DbContext would serialise the
   work and prove nothing.
2. **All tasks hit the same contended row** (same tenant, same series).
3. **The assertion is the invariant, exactly**: not "no exception", but the precise set
   of results (here: 50 distinct numbers that are exactly 1..50).
4. **A planted bug makes it fail.** If replacing the atomic statement with
   read-then-write does not turn the test red, the test is not exercising the race.
5. Enough contention to fail reliably when the code is wrong (50 here). A test that
   fails one run in ten is a defect in the test.

The proof of BR-02 is `Sales/SalesOrderReleaseTests.cs`,
`BR02_parallel_releases_never_make_available_negative`: 20 parallel releases with stock for 8,
exactly 8 succeed and 12 answer `inventory.insufficient_stock`, and the ledger, the balances
and the reservations agree. Every order has the same two items in opposite line order, so
locking the balances in line order could deadlock. Its two techniques, for the next parallel test:

- **Through HTTP**, because a module's internals are not visible to the test project:
  `Parallel_receipts_for_the_same_item_add_up_exactly` fires 20 receipts with
  `Task.WhenAll`, each with its own `api.CreateClientFor(...)`, and asserts every status
  and the exact balance.
- **A chosen order of two transactions** (ADR-0014): `SalesOrderReleaseTests` holds one
  transaction open with `OpenTransactionAsync` and asks PostgreSQL who waits for it
  (`WaitUntilBlockedByAsync`, `pg_blocking_pids`), instead of sleeping and hoping.
- **Reconciliation through raw SQL** that filters by tenant itself:
  `ShouldReconcileAsync` opens a connection for the tenant and compares every
  balance with the sum of its ledger entries.

## 6. Which rules have a proof today

From the test names on 2026-12-31 (`dotnet test --no-build --list-tests`):

| Rule | Proven by | Limit of the proof |
|---|---|---|
| BR-09 | `BR09_parallel_requests_never_get_the_same_number`; `GaplessNumberSeriesTests`; `BR09_the_format_of_a_year_with_invoices_cannot_be_changed`, `BR09_a_format_change_waits_for_the_years_first_posting` | the series of both kinds, and invoices: `BR09_parallel_postings_of_which_some_are_rolled_back_leave_no_gap`, `BR09_the_posting_date_can_be_earlier_and_its_year_gives_the_number`; credit memos: `BR09_credit_memos_posted_in_parallel_have_no_gap_and_their_own_series` |
| BR-11 | `BR11_block_and_unblock_change_the_flag` (items, customers), `BR11_a_blocked_customer_gets_no_new_order`, `BR11_a_blocked_item_cannot_be_added_until_it_is_unblocked`, `BR11_a_line_whose_item_was_blocked_later_can_still_be_changed_and_removed`, `BR11_BR17_an_order_with_everything_blocked_can_still_give_its_stock_back` | orders and shipments (`BR11_an_order_of_a_blocked_customer_is_shipped_only_after_unblocking`, `BR11_a_shipment_waits_for_a_block_of_the_customer_in_progress_and_then_refuses`, `BR11_a_block_of_the_customer_waits_for_a_shipment_in_progress`, `BR11_BR17_a_blocked_item_or_warehouse_does_not_stop_a_shipment`), with the release: `BR11_BR17_a_draft_with_something_blocked_is_released_only_after_unblocking`, and in parallel: `BR11_BR17_a_release_waits_for_a_block_in_progress_and_then_refuses`, `BR11_BR17_a_block_waits_for_a_release_in_progress`; invoices: `BR11_what_was_shipped_to_a_blocked_customer_can_be_invoiced`; credit memos and reversals, which nothing blocked stops: `BR11_a_blocked_customer_can_be_credited`, `BR11_BR17_BR35_nothing_blocked_stops_goods_from_coming_back` |
| BR-12 | `BR12_items_cannot_be_deleted`, `BR12_warehouses_cannot_be_deleted` | no delete endpoint |
| BR-17 | `BR17_block_and_unblock_change_the_flag`, `BR17_a_blocked_warehouse_refuses_receipts_until_it_is_unblocked`, `BR17_a_blocked_warehouse_still_takes_adjustments_both_ways`, `BR17_a_blocked_warehouse_gets_no_new_order`, `BR11_BR17_a_draft_with_something_blocked_is_released_only_after_unblocking`, `BR11_BR17_a_release_waits_for_a_block_in_progress_and_then_refuses`, `BR11_BR17_a_block_waits_for_a_release_in_progress`, `BR11_BR17_an_order_with_everything_blocked_can_still_give_its_stock_back`, `BR11_BR17_a_blocked_item_or_warehouse_does_not_stop_a_shipment` | complete |
| BR-08 | `BR08_an_order_and_its_invoice_keep_the_language_the_customer_had`, `BR08_the_copy_of_the_customer_does_not_follow_later_changes`, `BR08_a_line_keeps_the_items_name_price_and_vat_after_the_item_changes`, `BR08_a_shipment_keeps_its_copies_when_the_customer_and_the_item_change`, `BR08_a_shipment_copies_the_customer_and_the_items_from_the_order_not_from_the_master_data` | sales orders, shipments and invoices (`BR08_an_invoice_keeps_its_copies_when_the_seller_the_customer_and_the_item_change`) |
| BR-13 | the `BR13_` tests: the database (`RowLevelSecurityTests`), data layer (`TenantIsolationTests`), items, customers, warehouses, stock receipts, stock adjustments, sales orders, shipments, shipment reversals, invoices, credit memos, e-invoices and the API key, failed outbox messages, idempotency keys, number series, company information and its logo, payment terms, bank accounts, units of measure, VAT exemption reasons | per feature; a new entity is unproven until its own test exists |
| BR-15 | without a database `SerbianCompanyIdsTests`; `BR15_valid_pib_is_accepted`, `BR15_invalid_pib_answers_400`, `BR15_registration_number_must_be_8_digits`, `BR15_the_company_needs_a_valid_pib_and_registration_number` | complete: customers and the tenant's own company |
| BR-10 | without a database `VatTests`; the 2-decimal price rule is tested inside `Invalid_item_answers_400_naming_the_field`, without the id in a name; `BR10_vat_of_an_order_is_calculated_from_the_sum_of_its_lines_not_line_by_line`, `BR10_every_vat_rate_is_rounded_on_its_own_also_after_a_change_and_a_removal`, `BR10_orders_stored_before_the_rule_changed_get_their_vat_per_rate_in_every_tenant`, `BR10_half_a_para_is_rounded_away_from_zero` | sales orders, and invoices: `BR10_vat_of_an_invoice_is_calculated_per_rate_from_the_sum_of_its_lines`, `BR10_every_invoice_calculates_its_vat_from_its_own_lines`, `BR10_a_line_invoiced_in_parts_rounds_the_net_amount_of_every_part` |
| BR-18 | `BR18_an_item_already_on_the_order_answers_409_and_changes_nothing`, `BR18_the_database_refuses_a_second_line_for_the_same_item` | complete |
| BR-19 | `BR19_an_invoice_cannot_be_dated_before_a_shipment_it_charges`; the future date inside `An_invalid_invoice_answers_400_naming_the_field` | complete |
| BR-20 | `BR20_without_payment_terms_an_invoice_is_due_on_its_posting_date`, `BR20_the_due_date_is_the_posting_date_and_the_days_the_order_has_at_that_moment`, `BR20_invoices_posted_before_payment_terms_existed_are_due_on_their_posting_date_in_every_tenant` | complete |
| BR-21 | the `BR21_` tests in `BankAccountTests`: the number, one main account also when two requests meet, and the unique index; `BR21_the_pdf_has_the_current_main_bank_account_also_on_an_older_invoice` | complete |
| BR-22 | `BR22_a_customer_without_a_complete_address_gets_no_order_until_it_is_completed`, `BR22_an_invoice_without_a_complete_seller_or_customer_is_refused_and_takes_no_number`, `BR22_a_credit_memo_without_a_complete_seller_is_refused_and_takes_no_number`; the fields in `Invalid_customer_answers_400_naming_the_field` and `Invalid_company_answers_400_naming_the_field` | complete |
| BR-23 | `BR23_an_exempt_item_needs_a_reason_and_any_other_item_has_none` and the `BR23_` tests in `VatExemptionOnInvoiceTests`: the copies, an old item or line without a reason or a category, the refusal without a number, the PDF in both languages; the form of the code in `An_invalid_reason_answers_400_naming_the_field` | complete |
| BR-24 | the `BR24_` tests in `OutboxTests` (saved with the work, once per message with 12 dispatchers in parallel, the pauses, a dispatcher that dies, a late attempt, error texts, the running API) and in `OutboxEndpointTests` (the list and the restart) | complete; the handlers are the tests' own |
| BR-25 | the `BR25_` tests in `UnitOfMeasureTests` (an item needs a unit) and `UnitOfMeasureOnInvoiceTests` (the copies, an old item or line without a unit, the PDF); the form of the codes in `An_invalid_unit_answers_400_naming_the_field` | complete |
| BR-26 | `BR26_two_reasons_of_one_category_are_refused_on_one_invoice_and_posted_on_two`; `BR26_the_pdf_prints_both_texts_of_one_code_when_it_was_changed_between_two_lines`; `BR26_a_reason_whose_category_was_corrected_between_two_lines_stands_under_both`; `BR26_the_document_has_the_latest_text_of_a_reason_that_was_corrected_between_two_lines` | complete |
| BR-27 | the `BR27_` tests in `EInvoiceTests`: with the simulator the first submission, a missing key, a lost answer and a key replaced after it; with a fake SEF every kind of answer, a refusal, also after a lost answer, the last attempt, a restart, an unreadable key, parallel starts, a request without a connection, the confirmation that SEF does not have it, and the document | many invoices with failures: `BR24_BR27_BR30_with_30_percent_failures_...` |
| BR-28 | the `BR28_` tests in `FixedUnitOfMeasureTests`: receipts and adjustments, without stock, an item without a unit, a change and a first posting at the same time in both orders, parallel first receipts, the order of the locks, an order line in the old unit | complete, except that a missing `ORDER BY` in the locks is not caught (PostgreSQL happens to read by the primary key then); the marking of older items in the migration was checked by hand |
| BR-29 | the `BR29_` tests in `EInvoiceTests`, with a clock that the test moves: an outage of two hours with one invoice and with six, restarts of the API in the middle, an error of our own, a request that we cut off, 429, up to four invoices at which SEF always fails, refusals; the postponed message in `OutboxTests` | complete for one instance of the API; the thresholds themselves are not tested |
| BR-30 | the `BR30_` tests in `EInvoiceTests`: with the simulator both decisions, a lost answer, the check of one invoice and the acceptance test of phase 3; with a fake SEF missed days, a day that could not be read or saved, a key from before the reading, an outage, another tenant | complete; the time zone in which SEF counts a day is an assumption |
| BR-31 | without a database `SalesOrderStatusTests`; the `BR31_` tests in `CreditMemoTests`: quantities, prices, a quantity after a reduction, more than is left, the shipments, 10 in parallel, the dates, invoicing again at the order's price | complete |
| BR-32 | the `BR32_` tests in `CreditMemoTests`: every status of the e-invoice, an invoice without a submission, a submission that is never sent, one that starts during the credit | the statuses are set in the database by the test, not reached through SEF |
| BR-33 | the `BR33_` tests in `EInvoiceTests` (in the file `EInvoiceCorrectionTests.cs`): with the simulator a cancellation, a credit note and a lost answer of each; with a fake SEF every kind of answer to a cancellation, the status after a refusal, a missing key, an outage, both documents, the daily reading; the stored submissions in `InvoicingMigrationTests` | complete |
| BR-34 | the `BR34_` tests in the same file: goods wait for the correction, other goods do not, a credit note that is rejected, refused, unanswered or cancelled at SEF until it is settled, a late rejection | complete |
| BR-35 | without a database `SalesOrderStatusTests`; the `BR35` tests in `ShipmentReversalTests`: a part and all of a shipment, an open and a closed remainder, more than is left, invoiced goods before and after a credit memo, the next invoice, also while SEF does not have the correction and after a late rejection, a balance that is too large, everything blocked, 10 in parallel, an invoice at the same moment, shipments of the same items at the same moment | the credit memo's e-invoice status is set in the database by the test |
| BR-36 | the `BR36_` tests in `AuditTrailTests`: through the API, by background work and past the application, and a check that every table of a tenant has its trigger. The owner of the database can get around it |
| BR-37 | the `BR37_` tests in `AuditTrailTests`: the switch, who may use it, the time entries are kept, and the clean-up |
| BR-01 | `BR01_the_database_refuses_to_update_or_delete_ledger_entries` | PostgreSQL refuses as the application role (42501); a role with more rights is not prevented |
| BR-03 | `BR03_a_negative_adjustment_larger_than_the_available_stock_answers_409_and_posts_nothing`, `BR03_an_item_that_was_never_received_cannot_be_adjusted_down`, `BR03_the_lines_of_one_item_are_checked_together`, `BR03_parallel_negative_adjustments_never_take_the_stock_below_zero` (20 against 10 units), `BR03_the_database_refuses_a_negative_balance` | adjustments; reserved stock counts as gone (`BR03_reserved_stock_cannot_be_adjusted_away`); shipments: `BR02_BR03_parallel_shipments_and_releases_of_the_same_items_keep_the_balances_exact` |
| BR-06 | `BR06_the_database_refuses_to_update_or_delete_posted_receipts`, `BR06_the_database_refuses_to_update_or_delete_posted_adjustments`, `BR06_the_database_refuses_to_update_or_delete_posted_shipments` | receipts, adjustments, shipments and their reversals, invoices and credit memos (`BR06_the_database_refuses_to_update_or_delete_posted_invoices_and_credit_memos`) |
| BR-02 | `BR02_parallel_releases_never_make_available_negative` (20 releases, stock for 8), `BR02_parallel_releases_of_one_order_reserve_it_once`, `BR02_a_release_that_lacks_stock_on_any_line_reserves_nothing_and_names_the_short_lines`, `BR02_stock_reserved_by_one_order_is_not_available_to_another`, `BR02_parallel_reopens_and_cancels_of_one_order_give_its_stock_back_once`, `BR02_parallel_releases_reopens_and_cancels_keep_the_balances_exact`, `BR02_the_database_refuses_to_reserve_more_than_is_on_hand_or_less_than_nothing`, `BR02_BR03_parallel_shipments_and_releases_of_the_same_items_keep_the_balances_exact` | complete |
| BR-07 | `BR07_a_released_order_cannot_be_changed_or_released_again`, `BR07_a_reopened_order_can_be_changed_and_released_again`, `BR07_a_cancelled_order_is_final`, `BR07_an_order_with_something_shipped_cannot_be_changed_reopened_or_cancelled` | complete; invoiced orders: `BR07_an_invoiced_order_is_final` |
| BR-04 | `BR04_more_than_is_outstanding_answers_409_and_ships_nothing`, `BR04_parallel_shipments_of_one_order_ship_it_once`, `BR04_inventory_refuses_to_ship_more_than_is_reserved`, `BR04_the_database_refuses_to_ship_and_close_more_than_was_ordered_or_less_than_nothing` | complete |
| BR-16 | without a database `SalesOrderStatusTests`; `BR16_a_partial_shipment_keeps_the_rest_reserved_until_it_is_shipped`, `BR16_closing_ends_the_back_order_of_every_line_and_gives_back_only_its_own_stock`, `BR16_a_closed_remainder_cannot_be_shipped_closed_again_reopened_or_cancelled`, `BR16_a_shipment_and_a_closing_at_the_same_moment_let_exactly_one_through`, `BR16_the_second_of_a_shipment_and_a_closing_waits_for_the_first_and_answers_412`, `BR16_a_cancelled_order_has_nothing_outstanding_and_a_reopened_one_has_everything` | complete |
| BR-14 | `IdempotencyKeyTests` (how the key works), `IdempotentEndpointsTests` (every `POST`) | complete |
| BR-05 | `BR05_more_than_was_shipped_and_not_invoiced_answers_409_and_posts_nothing`, `BR05_parallel_invoices_of_one_order_charge_it_once`, `BR05_the_database_refuses_to_invoice_more_than_was_shipped_or_less_than_nothing`; with reversals the `BR05_BR35_` tests in `ShipmentReversalTests` | complete |

The ledger and the balances reconcile (specification §8, ADR-0004): `Ledger_and_balances_reconcile`,
and `ShouldReconcileAsync` at the end of the posting tests. Call it from every new posting test.

Which test protects which architectural invariant (tenancy, security, boundaries): the
table in mini-erp-architecture-contract §2.

Also proven without a BR id: the permission matrix (`PermissionMatrixTests`), a permission on
every endpoint (`EndpointPermissionTests`), a tenant on every entity
(`Every_entity_of_every_module_is_tenant_owned`), token
validation (`AuthenticationTests`), lost-update protection (the ETag tests), health
probes and Problem Details (`HostingTests`), module boundaries (`ModuleBoundaryTests`),
the transaction across modules (`CrossModuleTransactionTests`).

## 7. Reporting results

- Report the numbers from the run you just did: "`dotnet test`: <n> passed, 0 failed".
  If something failed, say which tests and paste the assertion message.
- "Passed locally" is not "CI is green". CI runs the Release configuration on Linux;
  check with `gh pr checks <number>` after pushing.
- Never weaken, skip or delete a test to get to green. A test that is wrong is fixed in
  the open, with the reason in the PR.
- Do the planted-bug check for new behaviour and report it in one line.
- The total belongs in the PR description, not in a document (mini-erp-claims-and-evidence §4).

## 8. Traps

| Trap | Why it bites | Do |
|---|---|---|
| Reusing a tenant id across tests | all tests share one database; counts, searches and number series collide | `Guid.NewGuid()` per test |
| Asserting `CUST-00001` with `TestTokens.TenantAlfa` | another test may have advanced Alfa's series | fresh tenant |
| Checking 404 with a role that lacks the permission | the request answers 403 before reaching the data; the test proves nothing about tenancy | the intruder is `Admin` |
| `PUT` without `If-Match` in a cross-tenant test | fine today (load comes first, so it is 404), but the test then also depends on handler order | send a valid ETag |
| Deserialising into the module's internal records | does not compile; and it would hide contract changes | private records in the test class |
| The `--list-tests` count taken as the number of tests | it lists fewer than a run reports: the validation theories whose rows are anonymous objects are listed once | quote the run total |
| A test class that runs the real e-invoice handlers, or leaves messages about e-invoices and expects that nobody handles them, outside the collection `EInvoiceTests.OneAtATime` | an attempt takes the due messages of its types from every tenant, so it handles those of a test in another class, and that one fails now and then (seen 2026-12-30 with `IdempotentEndpointsTests`) | `[Collection(EInvoiceTests.OneAtATime)]` |
| Moving the clock by a number of hours ("30 hours later") to reach a daily job | the test passes in the morning and fails in the evening, when that is two days later | move it to a time of day: `EInvoiceTests.Morning(clock, days)` |
| A test that a program passes a trace on, in this project | the telemetry of the API runs in the same process and records the traces of everybody, so the test passes also without the telemetry of the program (seen 2026-12-31 with `MiniErp.Web`) | check it by hand in the dashboard |
| Docker stopped | every integration test fails in the fixture, with a container error rather than an assertion | start Docker; mini-erp-build-and-run §7 |
| Parallel tasks sharing one scope or DbContext | no real concurrency; a DbContext is also not thread-safe | one scope per task |
| A test that passes with the feature removed | it asserts too little (status code only) | planted-bug check |

## When NOT to use this skill

| You need | Use |
|---|---|
| The commands and filters to run tests, Docker problems | mini-erp-build-and-run |
| How to write the feature under test | mini-erp-add-feature |
| What an invariant is and why it exists | mini-erp-architecture-contract |
| What to write in the PR, the planted-bug procedure | mini-erp-change-control |
| Whether a README or other document's sentence is backed by a test | mini-erp-claims-and-evidence |

## Provenance and maintenance

Written 2026-11-15 from `tests/`, PRs #3-#8 and a full green run that day. Re-verify
what may drift:

```bash
dotnet test                                                        # all green
dotnet test --no-build --list-tests | grep -oE "BR[0-9]+" | sort | uniq -c   # rule ids present in test names
ls tests/MiniErp.IntegrationTests tests/MiniErp.IntegrationTests/*/           # test classes
git grep -n "InternalsVisibleTo" -- src                            # expect MiniErp.Platform.csproj, MiniErp.EInvoiceSimulator.csproj, MiniErp.DemoData.csproj, MiniErp.Web.csproj and, to the unit tests, MiniErp.Sales.csproj and every module that has some
git grep -n "PostgreSqlBuilder" -- tests                           # image used by the tests
ls tests                                                           # the projects of §1
```
