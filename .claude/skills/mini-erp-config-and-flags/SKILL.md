---
name: mini-erp-config-and-flags
description: >
  Catalogue of every configuration axis in mini-erp. Adding or bumping a package,
  container image or tool is gated: load mini-erp-change-control first, then this.
  Load this when reading, adding or changing a setting in appsettings.json,
  appsettings.Development.json, launchSettings.json, compose.yaml, .env /
  .env.example, global.json, Directory.Build.props, Directory.Packages.props or
  dotnet-tools.json; when editing the Keycloak realm
  (deploy/keycloak/realm-mini-erp.json: a demo user, role, client, claim or tenant);
  when a port, connection string, JWT authority or audience must change; when asking
  "where does this value come from", "what is the default", "is this
  development-only", "why does the API not pick up my .env"; when the API refuses to
  start because configuration is missing; and when a constant in code acts as a
  switch (number series defaults, paging limits, permission names). Includes the
  checklist for adding a setting. How to start things is in mini-erp-build-and-run.
---

# mini-erp configuration and flags

Every knob in **mini-erp**, where it is set, its default, and who reads it. Values were
read from the files on 2026-11-15; each section ends in a command that prints the
current truth. When this skill and a file disagree, the file wins.

There are **no feature flags** in this project. "Flags" here means settings and the few
code constants that act as switches.

Terms, defined once:

- **Configuration key**: a name such as `ConnectionStrings:MiniErp`. In JSON the colon
  is nesting; as an environment variable it becomes a double underscore
  (`ConnectionStrings__MiniErp`).
- **Environment**: the value of `ASPNETCORE_ENVIRONMENT`. `Development` makes ASP.NET
  Core also read `appsettings.Development.json`.
- **Launch profile**: a named set of start options in `launchSettings.json`, used by
  `dotnet run`.

Settings live in files and environment variables. What varies per tenant is **data**,
not configuration (for example a tenant's number format, §5).

## 1. Runtime settings of the API

Sources, later ones override earlier ones: `src/MiniErp.Api/appsettings.json` →
`appsettings.Development.json` (Development only) → environment variables.

| Key | `appsettings.json` | `appsettings.Development.json` | Read by | If missing |
|---|---|---|---|---|
| `ConnectionStrings:MiniErp` | not set | `Host=localhost;Port=5432;Database=mini_erp;Username=mini_erp_app;Password=mini_erp_app_dev` (the application role, ADR-0012) | `DatabaseRegistration.AddMiniErpDatabase` | start-up throws "Connection string 'MiniErp' is missing" |
| `Authentication:Jwt:Authority` | not set | `http://localhost:8180/realms/mini-erp` | `SecurityRegistration.AddMiniErpSecurity` | start-up throws "...Authority and ...Audience must be configured" |
| `Authentication:Jwt:Audience` | `mini-erp-api` | inherited | same | same |
| `Authentication:Jwt:RequireHttpsMetadata` | `true` | `false` | same | defaults to `true` in code |
| `Logging:LogLevel:Default` / `Microsoft.AspNetCore` | `Information` / `Warning` | same | ASP.NET Core logging | framework defaults |
| `AllowedHosts` | `*` | inherited | ASP.NET Core host filtering | |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | not set | not set | `ObservabilityRegistration.AddObservability`, one in the API, one in `MiniErp.Web` and one in the simulator | no telemetry is exported (by design) |
| `Outbox:PollInterval`, `Outbox:HandlerTimeout`, `Outbox:MaxAttempts` | not set | not set | `OutboxRegistration.AddOutboxDispatcher` (`OutboxOptions`) | defaults in code: 5 seconds, 30 seconds, 8. Times are `hh:mm:ss`, at most an hour (a bare `60` means 60 days); a value out of range stops the start-up. The lease is twice `HandlerTimeout` (ADR-0019) |
| `RateLimiting:Burst`, `RateLimiting:RequestsPerSecond` | not set | not set (the launch profile `load` sets both to 10,000) | `RateLimits.AddRateLimits` (`RateLimitOptions`) | defaults in code: 100 and 20, for each user (ADR-0029). Below 1 the API does not start. `ApiFactory` raises the burst, because tests without a token share one limit |
| `EInvoicing:BaseUrl` | not set | `http://localhost:5200` (the simulator) | `InvoicingModule.AddEInvoicing` (`EInvoicingOptions`) | none: the API does not start without it. https, or http to this computer only, because the API key is in every request |
| `EInvoicing:Timeout` | not set | not set | same | 15 seconds; `hh:mm:ss`, at most a minute. `Outbox:HandlerTimeout` must be at least 5 seconds longer, or the API does not start: requests cut off by the outbox would hide an outage of SEF (BR-29) |
| `DataProtection:KeyDirectory` | not set | not set | `EncryptionKeysRegistration.AddEncryptionKeys` | in Development the user's profile; elsewhere the API does not start without it. The folder must survive a new version and be shared by all copies of the API (ADR-0021) |

The development connection string and the absence of secrets are deliberate: the
values are local defaults that match `compose.yaml`. Nothing here is a real credential.

**Development-only behaviour** (anything guarded by the environment or by a
Development-only value):

- `/openapi/v1.json` and `/scalar` are mapped only when `app.Environment.IsDevelopment()`.
- HTTP (not HTTPS) metadata from Keycloak (`RequireHttpsMetadata: false`).

The API never applies migrations; `Database:MigrateOnStartup` was removed on 2026-12-23
(ADR-0012).

**The migrator** (`src/MiniErp.Migrator`) reads `appsettings.json` and
`appsettings.<environment>.json` from its own output folder, then environment variables and
the command line. Its launch profile `migrate` sets `DOTNET_ENVIRONMENT=Development`.

| Key | `appsettings.json` | `appsettings.Development.json` | Read by | If missing |
|---|---|---|---|---|
| `ConnectionStrings:MiniErpMigrations` | not set | `Host=localhost;Port=5432;Database=mini_erp;Username=mini_erp;Password=mini_erp_dev` (the owner) | `MigratorRegistration.AddMiniErpMigrator` | the migrator throws "Connection string 'MiniErpMigrations' is missing" |
| `Logging:LogLevel` | `Default` Information, `Npgsql` and `Microsoft.EntityFrameworkCore.Database.Command` Warning | inherited | host logging | every SQL command is logged |

**The demo data program** (`src/MiniErp.DemoData`) has no settings file. Its two optional arguments are the addresses of the
API (`http://localhost:5100`) and of Keycloak (`http://localhost:8180`), in this order.

**The e-invoice simulator** (`src/MiniErp.EInvoiceSimulator`, port 5200) reads its settings like the API:

| Key | Default | Limits and meaning |
|---|---|---|
| `ConnectionStrings:Simulator` | database and user `e_invoice_simulator` (Development) | it does not start without it |
| `Simulator:FailureRate`, `Simulator:LostResponseRate` | 0.15 and 0.15 | shares of the requests to the API of SEF, together at most 1 |
| `Simulator:RejectionRate` | 0.1 | share of the invoices the simulated buyer rejects |
| `Simulator:LatencyMilliseconds` | 200 | 0 to 60000; holds the answer back after the work is done |
| `Simulator:DecisionDelaySeconds` | 10 | 0 to 86400 |

`PATCH /simulator/settings` changes the last five until the next restart (`SimulatorSettings.cs`). A value out of range stops the start.

**The login of the UI** (`src/MiniErp.Web`, port 5300, ADR-0033) reads its settings like the API, in `WebSettings.cs`:

| Key | Default | Meaning |
|---|---|---|
| `Api:BaseUrl` | `http://localhost:5100` (Development) | where `/api` is forwarded to |
| `Authentication:Oidc:Authority` | `http://localhost:8180/realms/mini-erp` (Development) | the realm |
| `Authentication:Oidc:ClientId`, `Authentication:Oidc:ClientSecret` | `mini-erp-web`; `mini-erp-web-dev` (Development) | the client in the realm file |
| `Authentication:Oidc:RequireHttpsMetadata` | `true`; `false` in Development | |

Without one of the first four it does not start. Constants: a session ends after 30 minutes without a request and 10 hours
after the login (`Sessions.cs`); the realm allows a pause of 35 minutes (`ssoSessionIdleTimeout`), because Keycloak counts from its last renewal of a token, up to 4.5 minutes before the last request, and 24 hours (`ssoSessionMaxLifespan`), because a new login goes on with a session that Keycloak still has (ADR-0035). A token is renewed 30 seconds before its end (`AccessTokens.cs`).
HTTPS has to end in this program: behind a proxy that ends it, the cookies would not be `Secure` and Keycloak would send the
browser back to an `http` address, because the headers of a proxy are not read.

`compose.app.yaml` gives every program its settings as environment variables and runs it outside Development (ADR-0034). A new
required setting goes there too, or the CI job `whole-system` fails. There is no deployment. Outside Development the API
needs at least `ConnectionStrings__MiniErp`, `Authentication__Jwt__Authority`, `EInvoicing__BaseUrl` and
`DataProtection__KeyDirectory` as environment variables, or it exits at start.

## 2. Launch profile

`src/MiniErp.Api/Properties/launchSettings.json` has two profiles. `dotnet run` uses the first, `http`:

| Setting | Value |
|---|---|
| `applicationUrl` | `http://localhost:5100` |
| `ASPNETCORE_ENVIRONMENT` | `Development` |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | `http://localhost:4317` (the dashboard container) |
| `launchBrowser` | `false` |

The second, `load`, is for the load test (load/README.md): Development, no telemetry, a rate limit of 10,000 for each
user, and only warnings in the log, because writing every SQL command to the console slows the API down. The simulator has the same two; its `load` never
fails on purpose.

`--no-launch-profile` drops the whole
profile, including the Development environment. The simulator's profile sets the same OTLP address.

## 3. Compose stack

`compose.yaml`, project name `mini-erp`. Overrides come from a git-ignored `.env` next
to it; `.env.example` lists them.

| Variable | Default | Used for |
|---|---|---|
| `POSTGRES_DB` | `mini_erp` | database name |
| `POSTGRES_USER` | `mini_erp` | database user |
| `POSTGRES_PASSWORD` | `mini_erp_dev` | database password |
| `POSTGRES_PORT` | `5432` | host port of PostgreSQL |
| `MINI_ERP_APP_PASSWORD` | `mini_erp_app_dev` | password of `mini_erp_app`, read by `deploy/postgres/init/01-application-role.sql` when the volume is created |
| `E_INVOICE_SIMULATOR_PASSWORD` | `e_invoice_simulator_dev` | password of the role `e_invoice_simulator`, read by `deploy/postgres/init/02-e-invoice-simulator.sql` when the volume is created |
| `KEYCLOAK_ADMIN` | `admin` | Keycloak admin user |
| `KEYCLOAK_ADMIN_PASSWORD` | `admin` | Keycloak admin password |
| `KEYCLOAK_PORT` | `8180` | host port of Keycloak (inside the container it stays 8080) |

`load/compose.yaml` adds the containers of the load test, with `HISTORY_ORDERS` (100000), `RATES` (5; orders per second,
a list looks for the limit) and `STEP_SECONDS` (60).

Not overridable (fixed in the files): in `compose.app.yaml` the ports `5100` (API), `5200` (simulator) and `5300` (`MiniErp.Web`); that every port of both files is open to this computer only (`127.0.0.1` and `[::1]`; a new port needs both, see the comment in `compose.yaml`); the dashboard ports `18888` (UI) and `4317` (OTLP),
the image versions, the volume name `postgres-data`.

| Image | Version (2026-11-15) | Licence (comment above it in the file) |
|---|---|---|
| `postgres` | `18.7-alpine` | PostgreSQL licence |
| `quay.io/keycloak/keycloak` | `26.8.2` | Apache-2.0 |
| `mcr.microsoft.com/dotnet/aspire-dashboard` | `13.6.5` | MIT |
| `locustio/locust` (in `load/compose.yaml`) | `2.49.0` | MIT |
| `mcr.microsoft.com/dotnet/sdk` (in `Dockerfile`, only for building) | `10.0.405-alpine3.25` | MIT; the packages of Alpine mostly MIT and GPL-2.0 |
| `mcr.microsoft.com/dotnet/aspnet` (in `Dockerfile`) | `10.0.16-alpine3.25-extra` | the same |

**Trap: `.env` does not reach programs on the host.** (In containers it does: `compose.app.yaml` passes its values on.) The API reads `appsettings.Development.json`,
not `.env`. If you change `POSTGRES_PORT`, `POSTGRES_PASSWORD`, `POSTGRES_USER` or
`POSTGRES_DB`, also set `ConnectionStrings__MiniErp` for the API; if you change
`KEYCLOAK_PORT`, also set `Authentication__Jwt__Authority` for the API and `Authentication__Oidc__Authority` for `MiniErp.Web`, and give the new address to the demo data program. Otherwise the API talks to
the old address. If you change `MINI_ERP_APP_PASSWORD`, set `ConnectionStrings__MiniErp`; if
you change the owner's, set `ConnectionStrings__MiniErpMigrations` for the migrator. The
simulator on the host does not read `.env` either: another port or `E_INVOICE_SIMULATOR_PASSWORD` also needs
`ConnectionStrings__Simulator`. The two `POSTGRES_*` values and the passwords of the two other roles
take effect only when the volume is created.

**Trap: the PostgreSQL image version appears four times.** `compose.yaml`, `load/compose.yaml`
(twice) and `tests/MiniErp.IntegrationTests/ApiFactory.cs` (`new PostgreSqlBuilder("postgres:18.7-alpine")`)
must name the same image, so tests run against the version used locally. Change all of them in
one commit.

**Keycloak realm** (`deploy/keycloak/realm-mini-erp.json`, imported by
`start-dev --import-realm`):

| In the realm | Value | Must match in code |
|---|---|---|
| Realm | `mini-erp` | `Authentication:Jwt:Authority` |
| Realm roles | `Admin`, `Sales`, `Warehouse`, `Finance` | `src/MiniErp.Platform/Security/Roles.cs` |
| Client `mini-erp-api` | the token audience | `Authentication:Jwt:Audience` |
| Client `mini-erp-web` | confidential client of the UI; its only redirect address is `http://localhost:5300/signin-oidc` | `Authentication:Oidc:ClientId` and `ClientSecret` of `MiniErp.Web` |
| Client `mini-erp-dev` | public client, password grant, local use only | the token command in mini-erp-build-and-run §4 |
| Token mappers | `tenant_id` (from a user attribute), `roles`, the audience | `src/MiniErp.Platform/Security/MiniErpClaims.cs` |
| Users | four per tenant, eight in all, password `dev-password` | tenant ids also in `tests/MiniErp.IntegrationTests/TestTokens.cs` |

**Trap: a role or claim renamed in the realm and not in code (or the reverse) makes
every request answer 403.**

To apply an edit of the realm file (Keycloak imports a realm only when it does not
exist yet, and it keeps its data inside the container):

1. `docker compose up -d --force-recreate keycloak` (a recreated container starts empty
   and imports again).
2. Get a fresh token and check `/api/platform/me`.

Not exercised on 2026-11-15.

## 4. Build and tooling settings

| File | Setting | Value | Effect |
|---|---|---|---|
| `global.json` | `sdk.version` / `rollForward` | `10.0.403` / `latestFeature` | any later 10.0 feature band is accepted; CI installs from this file |
| `global.json` | `test.runner` | `Microsoft.Testing.Platform` | `dotnet test` runs xUnit v3 on the new platform; test projects are `OutputType Exe` |
| `Directory.Build.props` | `TargetFramework` | `net10.0` | every project |
| | `Nullable` | `enable` | nullable reference types: `string?` may be null, `string` may not |
| | `ImplicitUsings` | `enable` | common namespaces need no `using` |
| | `TreatWarningsAsErrors` | `true` | a warning fails the build |
| | `AnalysisLevel` | `latest` | newest analyzers |
| (not set; SDK defaults for `net10.0`) | `NuGetAudit` / `NuGetAuditMode` / `NuGetAuditLevel` | `true` / `all` / `low` | every restore checks all packages, transitive ones included, for known vulnerabilities; with `TreatWarningsAsErrors` a finding fails restore and build. Print them: `dotnet msbuild src/MiniErp.Api/MiniErp.Api.csproj -getProperty:NuGetAudit -getProperty:NuGetAuditMode -getProperty:NuGetAuditLevel` |
| `Directory.Packages.props` | `ManagePackageVersionsCentrally` | `true` | versions live only here; project files reference packages without a version |
| | `CentralPackageTransitivePinningEnabled` | `true` | a version listed here also applies when the package arrives transitively; used for the `Security pins` group |
| `dotnet-tools.json` | `dotnet-ef` | `10.0.15` | local tool (MIT), restored with `dotnet tool restore`; JSON without comments, so its licence is written in `CLAUDE.md`'s "Repository layout" |
| `.gitattributes` | `* text=auto eol=lf` | | files are stored with LF, whatever the OS |

Package versions on 2026-11-15 (licence in a comment above each one in the file): EF
Core tooling and ASP.NET Core packages `10.0.15`, `Yarp.ReverseProxy` `2.3.0`, Npgsql packages `10.0.3`,
`EFCore.NamingConventions` `10.0.1`, OpenTelemetry `1.21.0`, `Scalar.AspNetCore`
`2.21.0`, `Fluid.Core` `3.0.1`, `PeachPDF` `0.10.2`, `PeachImage` `0.8.1`, `PdfPig` `0.1.16`, `Testcontainers.PostgreSql` `4.16.0`, `Shouldly` `4.3.0`, `xunit.v3` `4.0.3`.
Security pin since 2026-12-23: `Microsoft.Bcl.Cryptography` `10.0.16` (transitive, see
the comment in the file). Adding or bumping one is gated: mini-erp-change-control §5.

## 5. Constants that act as settings

Changing one of these changes behaviour visible to API clients. Treat it as a feature
change (tests, specification), not as configuration.

| Constant | Where | Value |
|---|---|---|
| Number series and default formats | `Platform/Numbering/NumberSeriesCodes.cs` | `CUST` → `CUST-` + 5 digits, `SO` → `SO-` + 5, `SHIP` → `SHIP-` + 5, `SHIPR` → `SHIPR-` + 5, `RCPT` → `RCPT-` + 5, `ADJ` → `ADJ-` + 5, `INV` → `INV-` and `CM` → `CM-`, each + year (2 digits) + `-` + 5, counted per year |
| Business day | `Platform/Time/BusinessCalendar.cs` | time zone `Europe/Belgrade`: a new sales order, invoice or credit memo without a date gets today's date there, and an invoice or credit memo refuses a later one; the clock is the `TimeProvider` registered in `Program.cs`, which tests replace |
| Series format limits | `Platform/Numbering/NumberSeries.cs` | digits 3..10, prefix up to 10 characters, years 2000..2099 |
| Document languages | `Platform/Printing/DocumentLanguages.cs` | `sr` (default) and `en`; a new one also needs its texts in `InvoicePdfLabels` and `CreditMemoPdfLabels` |
| Logo limits | `Platform/Companies/CompanyLogo.cs` | PNG, 1 MB, 2000 x 2000 pixels |
| Audit trail | `Platform/Auditing/AuditSettings.cs`, and again in the `AuditTrail` migration of Platform (the check constraint and `delete_old_audit_entries`); `AuditCleanUp.cs` | kept 12 months unless the tenant chooses 6 to 120; a changed number needs a migration too. Cleaned up once an hour, 100,000 entries at a time |
| Outbox | `Platform/Outbox/OutboxProcessor.cs`; the 30 days in `platform.delete_old_outbox_messages` (the `RowLevelSecurity` migration of Platform) | first pause 10 seconds, doubled after every attempt; processed messages are kept 30 days, and changing that needs a migration |
| Circuit breakers in front of SEF, one for each kind of request | `Invoicing/EInvoicing/SefCircuit.cs` | opens after 3 requests in a row without an answer; at most one request a minute while open; the invoice that made it waits 2 to 10 minutes |
| Reading the buyers' decisions | `Invoicing/EInvoicing/EInvoiceStatusReading.cs` | at 4:00 in Belgrade, every past day once, at most 28 days back |
| A request to SEF may still be on its way | `EInvoiceSubmission.MayBeOnItsWay` | 2 minutes after it left; must stay longer than the maximum of `EInvoicing:Timeout` (1 minute) |
| Permission names | `Platform/Security/Permissions.cs` | `catalog.read`, `catalog.write`, `catalog.vat-exemption-reasons.write`, `sales.customers.read`, `sales.customers.write`, `sales.payment-terms.write`, `sales.orders.read`, `sales.orders.write`, `sales.shipments.write`, `invoicing.invoices.read`, `invoicing.invoices.write`, `platform.number-series.manage`, `platform.company.read`, `platform.company.manage`, `platform.outbox.manage`, `platform.audit.read`, `platform.audit.manage`, `inventory.warehouses.read`, `inventory.warehouses.write`, `inventory.stock.read`, `inventory.stock.write` |
| Role names | `Platform/Security/Roles.cs` | `Admin`, `Sales`, `Warehouse`, `Finance` |
| Claim names | `Platform/Security/MiniErpClaims.cs` | `sub`, `preferred_username`, `tenant_id`, `roles` |
| Paging limits | `ItemEndpoints.cs`, `CustomerEndpoints.cs`, `PaymentTermsEndpoints.cs`, `UnitOfMeasureEndpoints.cs`, `VatExemptionReasonEndpoints.cs`, `WarehouseEndpoints.cs`, `BalanceEndpoints.cs` (`take`); `SalesOrderEndpoints.cs`, `OutboxEndpoints.cs`, `EInvoiceEndpoints.cs`, `AuditEndpoints.cs` (`limit`, cursor) | default 50, maximum 100 |
| Field lengths | the `Max...Length` constants in `Item.cs`, `Customer.cs`, `Warehouse.cs`, `PostedAdjustment.cs`, `PostedInvoice.cs`, `PostedCreditMemo.cs`, `PostedShipmentReversal.cs`, `InventoryLedgerEntry.cs`, `SalesOrder.cs`, `PaymentTerms.cs`, `BankAccount.cs`, `VatExemptionReason.cs`, `UnitOfMeasure.cs` | SKU 20, item name 100; customer name 100, address 200, postal code 5, city 100 (`SerbianAddress.cs`), email 254; warehouse code 10, name 100; payment terms code 10, name 100; bank name 100; VAT exemption code 30, category 2, text 500; unit of measure code 10, official code 3; reason of an adjustment, a credit memo or a shipment reversal 200; document number 20, of an invoice or a credit memo 35; posted by 255 |
| Schema names | `<Name>DbContext.SchemaName` | `platform`, `catalog`, `sales`, `inventory`, `invoicing` |
| Migrations history table | `ModuleDbContext.MigrationsHistoryTable` | `__ef_migrations_history` |
| Connections of one API | `DatabaseRegistration.MaxPoolSize` | 30, unless the connection string sets `Maximum Pool Size`; from the load test |
| Telemetry service name | `ObservabilityRegistration.ServiceName`, one in the API, one in `MiniErp.Web` and one in the simulator | `mini-erp-api`, `mini-erp-web`, `e-invoice-simulator` |

A tenant's number format (prefix, digits) is **data**, not configuration: an Admin
changes it with `PUT /api/platform/number-series/{code}`, and for a yearly series with
`PUT /api/platform/number-series/{code}/{year}` while that year has no numbers.

## 6. Test-time configuration

`tests/MiniErp.IntegrationTests/ApiFactory.cs` overrides, for the in-memory API:

- the Testcontainers database is created like `compose.yaml`'s: database and owner `mini_erp`,
  `MINI_ERP_APP_PASSWORD`, `E_INVOICE_SIMULATOR_PASSWORD`, and `deploy/postgres/init/` copied into
  `/docker-entrypoint-initdb.d` (the test project copies it to `postgres-init/` in its output);
- before the API starts, `MigratorRegistration.AddMiniErpMigrator` applies the migrations as the owner;
- environment `Development` (so OpenAPI is served);
- no outbox dispatcher runs, because it would take the messages of other tests; `OutboxTests` starts its own;
- `DataProtection:KeyDirectory` → a temporary folder, one for all hosts, deleted at the end;
- `ConnectionStrings:MiniErp` → the Testcontainers PostgreSQL, logged in as `mini_erp_app`;
- `MiniErp.Web` is started by its own tests (`Web/WebHostUnderTest.cs`), with stand-ins for Keycloak and the API;
- JWT validation → issuer `https://tests.mini-erp.invalid`, audience `mini-erp-api`, the
  test signing key from `TestTokens`. Keycloak is never contacted.

A test that needs a different setting uses `api.WithWebHostBuilder(b => b.UseSetting(key, value))`,
as `HostingTests` does for the unreachable database.

## 7. Adding a setting: checklist

1. Decide whether it is really configuration (differs per environment) or a constant
   (§5). Prefer a constant until something needs to vary.
2. Name the key `Section:Name`, and declare the name as a `public const string` in the
   registration class it belongs to (as `DatabaseRegistration.ConnectionStringName` and
   `MigratorRegistration.ConnectionStringName`), so code and tests refer to one name.
3. Give it a safe default in code or in `appsettings.json`. Put a development value in
   `appsettings.Development.json` only if a fresh clone needs it to run.
4. A required setting must fail fast at start-up with a message that says which key to
   set and where (see the two existing checks).
5. Never commit a real secret. Local secrets go in `.env` (git-ignored) with a
   placeholder in `.env.example`.
6. If it affects the compose stack, add `${NAME:-default}` in `compose.yaml` and the
   variable to `.env.example`.
7. Document it: the table in §1 or §3 here, and `CLAUDE.md` if a session needs it to
   run the project.
8. Add a test when the setting changes behaviour (`UseSetting` in a derived factory).

## 8. Database roles (ADR-0012, built 2026-12-23)

Two roles and two connection strings, kept in step in four places:

| Place | Owner (`mini_erp`) | Application (`mini_erp_app`) |
|---|---|---|
| `compose.yaml` / `.env` | `POSTGRES_USER`, `POSTGRES_PASSWORD` | `MINI_ERP_APP_PASSWORD`; the role is created by `deploy/postgres/init/01-application-role.sql` |
| Settings | migrator: `ConnectionStrings:MiniErpMigrations` | API: `ConnectionStrings:MiniErp` |
| Privileges | owns every schema and table | granted per table by the `GrantApplicationRole` migration of each module, and by the migration that creates any later table |
| Tests | `ApiFactory` migrates with the container's owner connection | `ApiFactory` starts the API with the same database, user `mini_erp_app` |

The role name `mini_erp_app` is fixed in the migrations; renaming it is a new migration.

## When NOT to use this skill

| You need | Use |
|---|---|
| Commands to start, stop, reset, get a token | mini-erp-build-and-run |
| Licence check before adding or bumping a package or image | mini-erp-change-control |
| Adding a permission, a number series or an entity (code, not settings) | mini-erp-add-feature |
| Why the tenant comes only from the token | mini-erp-architecture-contract |

## Provenance and maintenance

Written 2026-11-15 from the files named above. One-line re-verification for each part:

```bash
cat src/MiniErp.Api/appsettings.json src/MiniErp.Api/appsettings.Development.json   # §1
git grep -n "Configuration\[\|GetValue\|GetSection\|GetConnectionString\|IsDevelopment" -- src   # every place code reads configuration
cat src/MiniErp.Api/Properties/launchSettings.json                                  # §2
grep -n "image:\|:-" compose.yaml && cat .env.example                               # §3
git grep -n "postgres:" -- compose.yaml load tests                                  # the image must match in all
cat global.json Directory.Build.props dotnet-tools.json                             # §4
grep -n "Version=" Directory.Packages.props                                         # package versions
cat src/MiniErp.Platform/Numbering/NumberSeriesCodes.cs src/MiniErp.Platform/Security/Permissions.cs   # §5
```
