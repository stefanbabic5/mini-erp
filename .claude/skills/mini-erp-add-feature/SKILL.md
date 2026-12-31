---
name: mini-erp-add-feature
description: >
  Step-by-step recipe for adding or changing code in mini-erp in the house style.
  Load this when adding a feature folder to a module (entity, request/response
  records, validation, endpoints); when adding, changing or fixing an endpoint, an
  action (POST /{id}/something), a validation rule, an entity or a column; when
  creating an EF Core migration or the first DbContext of a module; when adding a permission, a number series or an error code; when
  adding a posted document or work that goes through the outbox;
  when copying src/Modules/MiniErp.Catalog/Items as a template; when dotnet ef
  migrations add or remove fails or produces an unexpected migration. The rules
  behind the recipe: mini-erp-architecture-contract. The tests each change needs:
  mini-erp-testing-and-qa. The gates: mini-erp-change-control.
---

# Adding a feature to mini-erp

How to add code so that it looks like the code already there. The reference
implementation is **`src/Modules/MiniErp.Catalog/Items/`** (items); the second example,
built from the same recipe, is `src/Modules/MiniErp.Sales/Customers/`. Read the
reference files before writing; this skill tells you what to copy and what must
change. `CLAUDE.md` ("Endpoint conventions") is the short statement of the rules.

Explicit, readable code is preferred over clever code: every line should be easy to
explain in a review (working agreement 7). No mediator and no mapper
library (ADR-0007). Handlers use the module's DbContext directly, as the reference
does; there is no repository layer to copy.

State on 2026-12-30: Catalog has items, units of measure and VAT exemption reasons; Sales has customers, payment terms, orders with lines, release, reopen, cancel and closing the remainder, posted shipments and their reversals;
Inventory has warehouses, stock receipts, stock adjustments, balances and reservations. Invoicing has
posted invoices and credit memos. For a document that posts stock, start from §7, "A posted document"; for one made from
another module's document, from `Invoicing/Invoices/`.

Before starting, on a branch (never `main`; see mini-erp-change-control):

```bash
dotnet tool restore
```
```bash
dotnet build
```

## 1. The shape of a feature

One folder per feature inside its module. Everything is `internal`: visible only
inside the module's own project.

| File | Contains | In the reference |
|---|---|---|
| `<Entity>.cs` | the entity: state and the methods that change it | `Item.cs` |
| `<Entity>Contracts.cs` | request and response records, the page record | `ItemContracts.cs` |
| `<Entity>Validation.cs` | field rules returning `Dictionary<string, string[]>` | `ItemValidation.cs` (customers keep validation in `CustomerContracts.cs`) |
| `<Entity>Endpoints.cs` | `Map<Entity>Endpoints` and one private static handler per endpoint | `ItemEndpoints.cs` |

Plus, outside the folder: a `DbSet` and mapping in the module's `<Name>DbContext.cs`, a
call in `<Name>Module.Map<Name>Module`, a migration, and tests under
`tests/MiniErp.IntegrationTests/<Module>/`.

## 2. Order of work

1. **Specification first.** If the feature adds or changes a business rule, a
   permission, an entity field or an endpoint convention, edit `docs/specification.md`
   in the same change (§4 domain model, §6 rules, §2 permissions). A new rule gets the
   next free `BR-` id.
2. **Entity** (§3).
3. **Mapping and migration** (§4).
4. **Contracts and validation** (§5).
5. **Endpoints** (§6), then register them in the module class.
6. **Permission**, if a new one is needed (§7).
7. **Tests** (mini-erp-testing-and-qa): happy path, permissions, validation, concurrency,
   the cross-tenant test that tries every endpoint, rule ids in names; and a unit test for every rule that can
   be decided from its input alone (mini-erp-testing-and-qa §1).
8. `dotnet build`, `dotnet test`, the planted-bug check, then update `README.md`
   ("What works today") and `CLAUDE.md` if a convention or the layout changed.

## 3. Entity checklist

Copy the structure of `Item.cs`:

- `internal sealed class X : ITenantOwned`. **Without `ITenantOwned` the entity has no
  tenant filter and no write guard**; `Every_entity_of_every_module_is_tenant_owned` fails.
- `public Guid TenantId { get; private set; }` and never assign it: the interceptor
  stamps it on insert.
- `Id = Guid.CreateVersion7();` in the public constructor (time-ordered GUIDs keep the
  primary key index compact).
- A private parameterless constructor for EF Core that sets non-nullable strings to
  `string.Empty`.
- Private setters; changes go through methods (`Update`, `Block`, `Unblock`) that also
  set `UpdatedAt = DateTimeOffset.UtcNow`.
- `public uint Version { get; private set; }` if the entity can be updated: it is the
  row version (`xmin`) and becomes the ETag.
- Length limits as `public const int Max...Length`, used by both the mapping and the
  validation.
- Money is `decimal`, 2 decimals (BR-10). Timestamps are `DateTimeOffset` in UTC.
- A doc comment naming the Business Central equivalent and the rules the entity carries.
- **A line or child entity is tenant-owned too** (an order line, a posted shipment
  line): it implements `ITenantOwned`, even where specification §4 lists its fields
  without `TenantId`. ADR-0003 puts a `TenantId` column on every tenant-scoped row,
  and only `ITenantOwned` gives a row its filter and write guard.
- Quantities are `decimal` with 3 decimals, `HasPrecision(18, 3)`; money stays at 2
  (BR-10).

## 4. Mapping and migration

In `<Name>DbContext.ConfigureModel` add the `DbSet` and the mapping. Rules:

- `ToTable("<plural_snake_case>")`; column names become snake_case automatically.
- Every unique index on something a user can see or enter starts with `TenantId`:
  `HasIndex(x => new { x.TenantId, x.Sku }).IsUnique()`. The one exception is an
  index on lines that starts with their document's id, `(ReceiptId, LineNo)` or `(OrderId, ItemId)`:
  the document id already belongs to one tenant.
- `HasMaxLength` on every string; `HasPrecision(18, 2)` on money.
- Enums are stored as text: `.HasConversion<string>().HasMaxLength(n)`.
- `.Property(x => x.Version).IsRowVersion()` maps `uint Version` to `xmin`.

Create the migration (Catalog shown; change project and context for another module):

```bash
dotnet ef migrations add <Name> --project src/Modules/MiniErp.Catalog --startup-project src/MiniErp.Api --context CatalogDbContext --output-dir Migrations
```

| Module | `--project` | `--context` |
|---|---|---|
| Catalog | `src/Modules/MiniErp.Catalog` | `CatalogDbContext` |
| Sales | `src/Modules/MiniErp.Sales` | `SalesDbContext` |
| Inventory | `src/Modules/MiniErp.Inventory` | `InventoryDbContext` |
| Invoicing | `src/Modules/MiniErp.Invoicing` | `InvoicingDbContext` |
| Platform | `src/MiniErp.Platform` | `PlatformDbContext` |

Then:

1. **Read the generated migration.** It must contain only what you intended, in the
   module's own schema, with `tenant_id` on the table and `xmin` as
   `rowVersion: true` where expected. Compare with
   `src/Modules/MiniErp.Catalog/Migrations/20261114223650_InitialCatalog.cs`.
2. Check the model and migrations agree (expected: "No changes have been made to the
   model since the last migration."):
   ```bash
   dotnet ef migrations has-pending-model-changes --project src/Modules/MiniErp.Catalog --startup-project src/MiniErp.Api --context CatalogDbContext
   ```
3. **A new table needs a grant in the same migration** (ADR-0012). Add, after the
   generated code in `Up`, the exact privileges the code needs, and revoke them in `Down`:
   ```csharp
   migrationBuilder.Sql("""
       GRANT SELECT, INSERT, UPDATE ON <schema>.<table> TO mini_erp_app;
       """);
   ```
   Posted documents and ledger-like tables get only `SELECT, INSERT` (BR-01, BR-06);
   master data may get `DELETE` (BR-12); balances and number series never do. A module's
   first migration also grants `USAGE ON SCHEMA <schema>`. Then add the table to
   `ExpectedTablePrivileges` in `tests/MiniErp.IntegrationTests/DatabasePrivilegeTests.cs`;
   without both, that test fails and the API gets `permission denied`.
   **It also needs the trigger of the audit trail** in the same migration (ADR-0030): copy one from the module's
   `AuditTrail` migration, with the `WHEN` clause for a table that is written only by a posting, and drop it in `Down`.
   Name a column with a secret or a picture in the third argument, or its content is recorded.
   `BR36_every_table_of_a_tenant_is_in_the_trail` fails without the trigger, but nothing notices a secret.
   **And the policy of row-level security** (ADR-0031): copy `ENABLE ROW LEVEL SECURITY` and `CREATE POLICY tenant_isolation` from the
   module's `RowLevelSecurity` migration. `BR13_every_table_is_protected` fails without it.
   A new column of `platform.outbox_messages` also has to be added to the result of `platform.claim_outbox_message`.
   **A migration that changes existing rows** needs its own test: the shared test database is
   migrated while empty, so such a statement never meets a row there. Migrate a separate
   database to the step before, fill it, migrate on (`Sales/SalesMigrationTests.cs`, `Invoicing/InvoicingMigrationTests.cs`). It runs as
   the owner and past the tenant filter, for the rows of every tenant, so the test fills two
   tenants. The gate for such SQL: mini-erp-change-control §7.
4. Run `dotnet test`: every integration test applies all migrations to a fresh database,
   through the migrator's code, and runs the API as the application role.

Rules for migrations:

- Never edit or delete a migration that is on `main`. A correction is a new migration.
- A migration that is only on your branch and is wrong: take it out and add it again.
  `dotnet ef migrations remove` does **not** work here: it asks the database whether the
  migration was applied, and the design-time connection has no password ("No password has
  been provided", seen 2026-12-23). Instead: delete the migration's two new files
  (`<timestamp>_<Name>.cs` and `.Designer.cs`), restore the snapshot with
  `git restore src/Modules/MiniErp.<Name>/Migrations/<Name>DbContextModelSnapshot.cs`
  (for a module's very first migration, delete the snapshot too), add the migration again
  and confirm with `has-pending-model-changes`. Done this way on 2026-12-23 for
  `StockReceiptsAndLedger`.
- Migration classes are public and live in `MiniErp.<Name>.Migrations`; the
  architecture test allows exactly that namespace.
- A connection error mentioning `mini_erp_design_time` during `dotnet ef migrations list`
  is harmless: the command tries the design-time connection string, fails and
  continues without the applied/pending status.

### First DbContext of a module

Every module has one today; Invoicing got its last (`src/Modules/MiniErp.Invoicing/InvoicingDbContext.cs`,
migration `InitialInvoicing`). To give a new module a database:

1. Create `<Name>DbContext.cs` in the module root, copying `CatalogDbContext.cs`:
   `internal sealed class <Name>DbContext(DbContextOptions<<Name>DbContext> options, ITenantContext tenantContext) : ModuleDbContext(options, tenantContext)`,
   with `SchemaName` (lower-case module name), `Schema`, and `ConfigureModel`. You cannot
   override `OnModelCreating`; it is sealed so the tenant filter is always applied.
2. In the same file add the design-time factory, copying
   `CatalogDbContextDesignTimeFactory`. `dotnet ef` needs it to build the context
   without a tenant.
3. In `<Name>Module.Add<Name>Module` call `services.AddModuleDbContext<<Name>DbContext>();`.
   That also records the context for the migrator. The migrator registers modules itself, so
   the module must be in `MigratorRegistration.AddMiniErpMigrator` too.
4. Create the first migration, as it was done for Invoicing (schema `invoicing`):
   ```bash
   dotnet ef migrations add InitialInvoicing --project src/Modules/MiniErp.Invoicing --startup-project src/MiniErp.Api --context InvoicingDbContext --output-dir Migrations
   ```
5. Add the new schema to `ExpectedSchemaPrivileges` in `DatabasePrivilegeTests.cs` (its
   tables go to `ExpectedTablePrivileges`, as for every new table).
6. No new package reference is needed: EF Core arrives through the reference to
   `MiniErp.Platform`.

Last done for Invoicing on 2026-12-27; follow the existing contexts line by line.
When it is done, add the module's row to the table above and to mini-erp-build-and-run §5.

## 5. Contracts and validation

- Requests and responses are `internal sealed record`s.
- **Every request field is nullable** (`string?`, `decimal?`, `VatRate?`), so a missing
  value becomes a field error from validation instead of a deserialisation failure.
- The response has a static `From(entity)` method: mapping by hand, in one place.
- Lists return a page record whose first property is named after the resource: `ItemPage(IReadOnlyList<ItemResponse> Items, int Skip, int Take, int Total)`, `CustomerPage(... Customers, ...)`.
- Validation returns `Dictionary<string, string[]>` keyed by the **camelCase JSON field
  name** (`"unitPrice"`), with messages a user can act on; mention the rule id when one
  applies (`"... (BR-10)"`). Trim text before checking lengths.
- Enums travel as names (`"Standard"`); validate with `Enum.IsDefined` (true only for
  a value the enum declares).
- Codes (SKU, warehouse code) are trimmed, validated against an ASCII pattern that allows
  both cases, and only then upper-cased (`ToUpperInvariant`), as a Business Central Code
  field does. Upper-casing first would let some non-ASCII letters through ("ſ" becomes
  "S"). References: `ItemEndpoints.CreateAsync`, `WarehouseEndpoints.CreateAsync`.

## 6. Endpoint checklist

Copy `ItemEndpoints.cs`. For each endpoint:

- [ ] Mapped inside `Map<Entity>Endpoints(this RouteGroupBuilder module)`, on
      `module.MapGroup("/<plural>")`. Ids in routes are `{id:guid}`.
- [ ] `.RequireAuthorization(Permissions.X)`. Never a role, never nothing:
      `Every_endpoint_requires_a_permission_or_is_a_listed_exception` fails.
- [ ] `.WithName("VerbNoun")` (unique across the API), and `.WithSummary(...)` when the
      name does not say enough.
- [ ] The handler is a private static async method that takes the DbContext and a
      `CancellationToken`, and passes the token to every EF call.
- [ ] The return type is `Results<...>` listing every outcome, built with
      `TypedResults.*`, so OpenAPI shows each response.
- [ ] Reads use `AsNoTracking()`.
- [ ] Not found (including another tenant's id) → `TypedResults.NotFound()`. Do not add
      a tenant check by hand: the query filter already did it.
- [ ] Validation failure → `TypedResults.ValidationProblem(errors)` (400).
- [ ] Business conflict → `TypedResults.Problem(statusCode: 409, title, detail, extensions: { ["code"] = "<module>.<snake_case>" })`.
      Existing codes: the `git grep` for error codes under "Provenance and maintenance". A
      code is part of the API: never rename one.
- [ ] A unique-index violation is caught as
      `DbUpdateException` whose inner exception is `PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }`.
      If the table has more than one unique index, also match `ConstraintName`
      (as `CustomerEndpoints.IsDuplicateTaxId` does).
- [ ] `GET` one and `POST` create set the ETag: `ConcurrencyHeaders.SetETag(response, entity.Version)`.
      Create returns `TypedResults.Created($"/api/<module>/<plural>/{id}", body)`.
- [ ] `PUT` follows this order exactly: load (404) → `ConcurrencyHeaders.TryReadIfMatch`
      (428 / 412) → compare `Version` (412) → validate (400) → change → `SaveChangesAsync`
      inside `try`, `catch (DbUpdateConcurrencyException)` → `ConcurrencyHeaders.PreconditionFailed()`
      → set the new ETag.
      Exception: a change of a document's **line** saves the header before the line, in one
      transaction (`SalesOrderLineEndpoints.ChangeOrderAsync`; invariant I23).
      Exception: a record of which a tenant has exactly one is created by its first `PUT`, without
      `If-Match`, so it never answers 404 (`Companies/CompanyInformationEndpoints.PutAsync`).
- [ ] Business operations are actions: `POST /{id}/<verb>`, returning `NoContent` or the
      changed resource.
- [ ] Master data is blocked, not deleted (`CLAUDE.md`): no `MapDelete` for it today.
      BR-12 forbids deleting an item or warehouse with ledger entries; deleting one
      without them is allowed by the rule (the database grants `DELETE`, ADR-0012) but
      needs its own decision and a test that refuses it once entries exist. This is not a ban on every removal: lines of
      a draft order can be removed (specification §5).
- [ ] Lists of master data: `search` with `EF.Functions.ILike` (case-insensitive
      `LIKE`), a stable `OrderBy`, `skip`/`take` clamped
      (default 50, maximum 100), and `Total`. **Lists that grow (ledger, documents) use
      cursor paging, `?after=...&limit=...` (specification §7)**; copy
      `Sales/Orders/SalesOrderEndpoints.ListAsync` (newest first, cursor = id of the last
      row seen, `Next` null on the last page).
- [ ] A new state-changing `POST` accepts an `Idempotency-Key` (BR-14, ADR-0015): add
      `.AcceptsIdempotencyKey()`, do the writes in `CrossModuleTransaction.RunAsync`, and end the
      unit of work with `await idempotentResponse.StoreAsync(result, cancellationToken)`, after the
      ETag is set. **Load what you change inside the unit**: after a concurrent change the tracked
      entities are forgotten and the unit runs again, so a change made to an entity loaded before it
      would be lost while the request answers success. Validation, the document number and calls to contracts that do not join stay
      before the transaction. Reference: `Inventory/Receipts/ReceiptEndpoints.PostAsync`. Add it
      to `IdempotentEndpointsTests.BR14_every_post_can_be_repeated_and_does_its_work_once`, which fails
      until every `POST` is repeated there: a handler that forgets to store still works, but does the
      work twice. That test cannot see it for an action that answers an empty 204; prove those by their
      effect (`BR14_a_late_repeat_of_a_block_or_unblock_does_not_undo_what_came_after_it`).
- [ ] A new conflict code follows `<module>.<snake_case>`. Reuse one that already means the
      same: `inventory.insufficient_stock` is also the code for a release that lacks stock
      (ADR-0008).

Then register the group in the module class:
`endpoints.MapModuleGroup(Name).MapItemEndpoints().Map<Entity>Endpoints();` (each
`Map...Endpoints` returns the module group so calls chain).

A number from a series: inject `INumberSeriesService` into the handler and call
`NextAsync(NumberSeriesCodes.X, cancellationToken)` **after** validation and before
`SaveChanges` (as `CustomerEndpoints.CreateAsync` does). It commits on its own, so a
failed save leaves a gap; that is allowed for these series (ADR-0009). Do not use it
for the numbers of invoices and credit memos: they come from `IGaplessNumberSeries.NextAsync(code, documentDate, ...)`, called
**inside** `CrossModuleTransaction` and as late as possible, because it holds the counter until the end.

## 7. Smaller recipes

**A new permission** (four places, or a test fails):

1. `src/MiniErp.Platform/Security/Permissions.cs`: the constant, and add it to `All`
   (the authorization policy is created from `All`).
2. `src/MiniErp.Platform/Security/RolePermissions.cs`: grant it to roles. `Admin` gets
   everything through `Permissions.All`.
3. `docs/specification.md` §2: the row in the permission table.
4. `tests/MiniErp.IntegrationTests/PermissionMatrixTests.cs`: one row per role in
   `Matrix`. `Every_permission_is_in_the_matrix` fails until you do. A permission granted to `Sales` is also
   listed in `AuthenticationTests.Valid_token_identifies_user_tenant_roles_and_permissions`.

Naming: lower-case, dot-separated, module first, like the existing ones
(`catalog.read`, `sales.customers.write`, `platform.number-series.manage`).

**A new number series** (gaps allowed; `Yearly: true` for one without gaps): add the code constant and its default format to
`NumberSeriesCodes` (`Defaults`). It then appears in `GET /api/platform/number-series`
and works with `INumberSeriesService.NextAsync`; a yearly one with `IGaplessNumberSeries.NextAsync`. Update specification §4.5 and the expectations in
`NumberSeriesEndpointTests`.

**A new action on an existing entity:** a method on the entity, a `MapPost("/{id:guid}/<verb>")`
with a permission, the handler, a test for the action, a 403 test for a role without
the permission, and one more line in the entity's cross-tenant test.

**A call from one module to another** (ADR-0011; reference: `ICatalogItems`):

1. If the offering module has no contracts project yet, create
   `src/Modules/MiniErp.<Name>.Contracts/` (an empty SDK project, no references), add it to
   `MiniErp.slnx`, reference it from the offering module, and add it to
   `Modules.Contracts` in `tests/MiniErp.ArchitectureTests/Modules.cs` (plus a project
   reference in that test project).
2. In it, a public interface shaped for the caller (work on a set of ids, one query) and
   public records for the results. No logic, no EF Core, no tenant id parameter.
3. In the offering module, an `internal` class implements it on top of its own DbContext;
   register it in `Add<Name>Module` (`services.AddScoped<IThing, Thing>()`).
4. The calling module references only the contracts project and takes the interface as a
   handler parameter.

**Work after a commit** (BR-24, ADR-0019; a call to another system, never made inside a transaction). Built
once, in `Invoicing/EInvoicing/`:

1. Inside `CrossModuleTransaction.RunAsync`, call `IOutbox.AddAsync(type, payload)`. The payload is ids of
   documents that do not change, and what tells an old message from the current one (`SubmitEInvoice.RequestId`).
2. Implement `IOutboxHandler` in the module. It is idempotent (the same message can come twice), passes its
   cancellation token on, and throws when the attempt failed. When the other system is down for everyone it throws
   `OutboxPostponedException`, which does not count the attempt (ADR-0023). The current tenant is the message's.
3. Register it with `AddOutboxHandler<T>(type)`, one per type, in a method that only the API calls: the migrator
   has no settings for it (`InvoicingModule.AddEInvoicing`).
4. Work that repeats leaves the message for the next time in the transaction that saves its result, with
   `AddAsync(type, payload, notBefore)`. Its last attempt must not fail, or the chain ends
   (`ReadStatusChangesHandler`, ADR-0024).
5. Tests run `OutboxProcessor` themselves, with a clock moved over the pauses (`EInvoiceTests.AttemptAsync`).

**A posted document** (built twice: `Inventory/Receipts/`, then `Inventory/Adjustments/`;
copy the second when stock can go down). Every posting leaves an immutable document with
lines next to its ledger entries.

1. **Specification**: the document in §4, its number series in §4.5, the permission in §2.
2. **Entities**: a header (`No`, `PostedAt`, `PostedBy`, `const string DocumentType`) and
   lines (`LineNo`, `ItemId`, copies of the SKU and name, BR-08; a positive quantity). Both
   `ITenantOwned`; no `Version`, no `UpdatedAt` and no method that changes them (BR-06).
3. **Migration**: grant `SELECT, INSERT` only, and list both tables in
   `ExpectedTablePrivileges`.
4. **Validation in two steps**: the shape without the database (`ValidateShape`), then the
   references (`ValidateReferencesAsync`). Items come from `ICatalogItems` in one call for all
   lines. An unknown and another tenant's id give the same 400 on the field
   (`lines[2].itemId`).
5. **State that refuses** answers 409, not 400: `StockProblems`. Specification BR-17 says
   which documents a blocked warehouse refuses; adjustments are not among them.
6. **Number and time before the retry**: `INumberSeriesService.NextAsync`, `postedAt` and
   `postedBy` (the user name from the token) are taken once, outside `StockWriteRetry`. A number
   without gaps is the exception: it is taken inside the transaction, as late as possible (§6).
7. **Everything else inside `StockWriteRetry.SaveAsync`**, built again on every attempt:
   first `ICatalogItems.FixUnitsOfMeasureAsync` (BR-28, ADR-0022), then
   `StockBalances.ApplyAsync` with signed quantities (return `false` on a shortage), the
   document, one `InventoryLedgerEntry` per line. One `SaveChanges`, one transaction; its
   `afterSave` callback builds the 201 and stores it for the idempotency key.
8. **Map the outcomes**: `Refused` → `InsufficientStock`, `Conflict` → `ConcurrentUpdate`, a
   violated `OnHandNotNegativeConstraint` → `InsufficientStock([])`, `NumericValueOutOfRange`
   → `QuantityOutOfRange`.
9. **Endpoints**: `POST /` (201 with the body) and `GET /{id}`. No `PUT`, no `DELETE`, no ETag.
10. **Tests** (`StockAdjustmentTests`, data from `StockTestData`): the balance and the entries
    after posting, all or nothing, a parallel test, reconciliation, the ids of another tenant
    in the body and in the route, and a
    `BR06_the_database_refuses_...` test in `DatabasePrivilegeTests`.

A shipment (`Sales/Shipments/`) does not fit this recipe whole: the document is in Sales, and Inventory
writes the ledger and the balances behind `IStockShipments`, so it also uses the next recipe. A shipment reversal is the same in the other direction.

**A document that corrects a posted one** (built twice: `Invoicing/CreditMemos/`, then
`Sales/Shipments/` with `ShipmentReversalEndpoints`). The original is never changed (BR-06):

1. The correction is a posted document of its own, with its own number series and a required reason; its
   lines point to the lines of the original.
2. What is left of the original is **added up** from its earlier corrections, never stored on it
   (`CreditableLine`, `ReversedQuantities`), and added up inside the transaction, after the order's row was
   locked (I23). Before that, two corrections at once would both see the same rest.
3. Find everyone who reads the original's quantities and decide what the correction means to them, also across a
   contract. A line of which everything came back still has to be in the list: when it was left out, goods could
   be invoiced again while SEF still had the old invoice (`ISalesOrderInvoicing`, `ShipmentAllocation.Free`).
4. Ask what must be corrected first: an invoiced shipment comes back only after a credit memo (BR-05).
5. **Tests**: more than is left over several corrections, 10 in parallel, a correction at the same moment as the
   posting that uses the same goods, and the next ordinary document after a correction.

**One transaction across two modules** (ADR-0013; reference:
`Sales/Orders/SalesOrderActionEndpoints.ReleaseAsync` and
`Inventory/Reservations/StockReservations.cs`):

1. The module that owns the operation takes `CrossModuleTransaction` in its handler. The other
   module offers a contract; its implementation starts with `transaction.JoinAsync(db)`, which
   throws outside a transaction.
2. **Before** `RunAsync`: the 404, `If-Match` and status checks. Do not call a contract method
   that does not join from inside the transaction: it takes a second connection from the pool,
   which could exhaust the pool under load.
3. **Inside**: join, read again with tracking, return `false` if the version is no longer the one
   checked, check what may be blocked, change, `SaveChanges`. Master data that must not change
   before the commit is read with a `FindAndLockAsync` (`FOR SHARE`, ADR-0014), which joins. Everything is built from this read, because the unit may
   run again. Reset variables that the callback sets for the outside.
4. **Order of writes**: the document's own row first, then its lines, then the balances. EF Core writes
   changed lines before the header, so an operation that changes both saves the header alone first
   (`SalesOrder.Touch`). Without it the loser of a race broke a check constraint on the line and
   answered 500 instead of 412 (found 2026-12-26, `BR16_the_second_of_a_shipment_and_a_closing_waits_for_the_first_and_answers_412`). The same order in every operation also
   keeps them from deadlocking. Two requests for one
   document then meet at its row, and the second answers 412. The other way round it fails on
   the unique index of the reservations.
5. Map the outcomes: `Refused` (the reason is in your own variables), `Conflict` → 409
   `inventory.concurrent_update` for stock, `ConcurrencyHeaders.ConcurrentUpdate`
   (`platform.concurrent_update`) for an action on master data.
6. List the operation in `CLAUDE.md`, "Transactions across modules" (ADR-0001 asks for it).

## 8. Traps

| Trap | What happens | Avoid by |
|---|---|---|
| Entity without `ITenantOwned` | rows are visible to every tenant; `Every_entity_of_every_module_is_tenant_owned` fails | the entity checklist; write the cross-tenant test first |
| Endpoint without a permission | every role can call it (the fallback policy asks only for a tenant); `EndpointPermissionTests` fails | `.RequireAuthorization(Permissions.X)`; the exception list in that test is for endpoints that truly need none |
| A unique index without `TenantId` | tenant B cannot use a SKU tenant A used | start every unique index with `TenantId`; test "the same value in another tenant is allowed" |
| A public type in a module | `Module_exposes_only_its_registration_class_and_migrations` fails | `internal` by default |
| A new child added through its parent's collection, with an id the entity sets itself | EF Core takes it for an existing row and sends an `UPDATE`, which matches nothing: `DbUpdateConcurrencyException` | `.Property(x => x.Id).ValueGeneratedNever()` on the child, as on `SalesOrderLine` |
| A line changes but its document's row does not | the ETag stays the same and a concurrent change is lost | change the header in the same method (`SalesOrder.LinesChanged` always sets `UpdatedAt`) |
| Two requests add a line under the same ETag | EF Core writes the line before the header, so the loser fails on the line's unique index instead of the header's version, which would be a 500 | save the header first (`SalesOrderLineEndpoints.ChangeOrderAsync`): the second request waits there and finds a new version |
| A `ProjectReference` from one module to another | `Module_does_not_depend_on_another_module` fails | contracts only; see §7, "A call from one module to another" |
| Writing stock balances without `StockWriteRetry` (ADR-0008) | concurrent postings on the same item and warehouse fail with `DbUpdateConcurrencyException` or a duplicate balance key | build the whole unit of work inside `StockWriteRetry.SaveAsync`, which clears the change tracker and rebuilds from a fresh read; take a document number before it, not inside. An operation that another module leads uses `CrossModuleTransaction` (§7) |
| Error dictionary keyed `"UnitPrice"` | clients and tests expect `"unitPrice"` | camelCase keys |
| Validating before the `If-Match` check in `PUT` | a stale client gets 400 instead of 412; differs from the reference | the order in §6 |
| Changing an entity without a migration | `has-pending-model-changes` reports changes; tests fail on a missing column | always run the check |
| An unused `using`, parameter or variable | the build fails: warnings are errors | fix it, do not suppress |
| Raw SQL (other than the `GRANT` of §4) | bypasses the tenant filter and the interceptor, so only row-level security is left (ADR-0031) | avoid; it needs the maintainer's agreement before it is written (mini-erp-change-control §7) and always a tenant parameter; a migration that corrects existing rows covers every tenant (§4) |

## When NOT to use this skill

| You need | Use |
|---|---|
| Which tests to write and how | mini-erp-testing-and-qa |
| Why a rule exists, or whether a design is allowed | mini-erp-architecture-contract |
| Adding a package the feature needs | mini-erp-change-control §5 |
| A setting rather than code | mini-erp-config-and-flags |
| Updating the specification, README or writing an ADR | mini-erp-docs-and-writing |
| Stock reservation or the inventory ledger | ADR-0004 and ADR-0008 first, then mini-erp-architecture-contract §2 (I17 to I19) and mini-erp-testing-and-qa §5 (the proof standard); for an operation across two modules, §7 here |

## Provenance and maintenance

Written 2026-11-15 from `src/Modules/MiniErp.Catalog`, `src/Modules/MiniErp.Sales`,
`src/MiniErp.Platform` and PRs #6-#8. The `dotnet ef` commands for `list` and
`has-pending-model-changes` were run that day; `migrations add` was last run for PR #53;
`migrations remove` fails here (§4). The posted document recipe was written 2026-12-24 from
receipts and adjustments. Re-verify what may drift:

```bash
ls src/Modules/MiniErp.Catalog/Items src/Modules/MiniErp.Sales/Customers   # the file set of a feature
git grep -n "RequireAuthorization" -- src/Modules                          # every endpoint has a permission
git grep -nE '"(catalog|sales|inventory|invoicing|platform)\.[a-z]+_[a-z_]+"' -- src   # existing error codes
git grep -n "AddModuleDbContext<" -- src                                   # which modules have a DbContext
cat src/MiniErp.Platform/Security/Permissions.cs                           # current permissions
dotnet ef migrations has-pending-model-changes --project src/Modules/MiniErp.Catalog --startup-project src/MiniErp.Api --context CatalogDbContext
```
