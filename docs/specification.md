# Mini ERP: specification

**Status:** draft v0.3 · **Owner:** Stefan · **Last updated:** 2026-12-31
**Name:** `mini-erp` (code namespace `MiniErp`)

---

## 1. Purpose

A multi-tenant backend for small businesses that covers **catalog → inventory → sales orders → shipments → invoices → e-invoice submission**. It is modelled on how a real ERP (Microsoft Dynamics 365 Business Central) posts documents, rebuilt from scratch on .NET.

This is a **personal project**, not a product. Its aim is to do the hard parts of backend development properly: correctness under concurrency, transactional integrity, isolation between companies (tenants), clean module boundaries, resilience to an unreliable external system, and real tests against a real database. Scope decisions favour depth in those areas over breadth of features.

### Goals
| # | Goal | How it is proven |
|---|---|---|
| G1 | Correct business logic in a non-trivial domain | Posting rules, append-only ledger, invariants enforced and tested |
| G2 | Correctness under concurrency | Two orders racing for the last unit: exactly one wins, proven by a parallel integration test |
| G3 | Transactional integrity | Posting is all-or-nothing; events leave through a transactional outbox |
| G4 | Resilience | Integration with a deliberately flaky e-invoice simulator: retries, timeouts, circuit breaker, idempotency |
| G5 | Security and isolation | OIDC auth, role-based permissions, strict tenant isolation, with tests that try to cross tenants |
| G6 | Operability | One-command local start, structured logs, traces, metrics, health checks |
| G7 | Engineering discipline | CI, integration tests on real PostgreSQL, ADRs for every significant decision, documents that claim only what is proven |

### Non-goals
- A frontend. The API is the product until phase 4 (see §8).
- Accounting: general ledger, chart of accounts, VAT returns. Invoices stop at "posted and submitted".
- Purchasing. Stock comes in through a simple receipt or adjustment journal.
- Multiple currencies (everything is in RSD), units-of-measure conversion, lot or serial tracking, pricing rules beyond a unit price per item.
- Production hosting. The system must run locally; a hosted demo is optional.

### Hard constraint: free only
Everything used must be free: open-source tools and libraries, or free tiers that need no payment. No paid cloud services and no commercially licensed libraries. See [ADR-0007](adr/0007-free-dependencies-only.md). Cloud-specific choices stay behind configuration and adapters, so that a paid managed service could replace a container with a configuration change rather than a rewrite.

---

## 2. Users and roles

Users belong to exactly one **tenant** (a company). Roles are per user:

| Role | Can do |
|---|---|
| `Admin` | Everything in the tenant, including number series and user roles |
| `Sales` | Customers and sales orders: create, release, reopen, cancel, close the remainder |
| `Warehouse` | Warehouses, stock receipts and adjustments, posting shipments and their reversals |
| `Finance` | Payment terms, VAT exemption reasons, posting invoices and credit memos, e-invoice submission and status, restarting failed background work, reading the audit trail |

Everyone in a tenant can read the catalog and stock levels.

### Permissions

Endpoints require a **permission**, never a role. Roles grant permissions through one matrix in code (`RolePermissions`), and `PermissionMatrixTests` checks it against this table. Permissions are added as phases add features.

| Permission | Admin | Sales | Warehouse | Finance |
|---|:-:|:-:|:-:|:-:|
| `catalog.read` | ✓ | ✓ | ✓ | ✓ |
| `catalog.write` (items, units of measure) | ✓ | | ✓ | |
| `catalog.vat-exemption-reasons.write` (`catalog.read` reads them) | ✓ | | | ✓ |
| `sales.customers.read` | ✓ | ✓ | ✓ | ✓ |
| `sales.customers.write` | ✓ | ✓ | | |
| `sales.payment-terms.write` (`sales.customers.read` reads them) | ✓ | | | ✓ |
| `sales.orders.read` | ✓ | ✓ | ✓ | ✓ |
| `sales.orders.write` (create and change orders) | ✓ | ✓ | | |
| `sales.shipments.write` (post shipments and their reversals; `sales.orders.read` reads them) | ✓ | | ✓ | |
| `invoicing.invoices.read` | ✓ | ✓ | ✓ | ✓ |
| `invoicing.invoices.write` (post invoices, start their submission as e-invoices) | ✓ | | | ✓ |
| `platform.number-series.manage` | ✓ | | | |
| `platform.company.read` (the tenant's own company) | ✓ | ✓ | ✓ | ✓ |
| `platform.company.manage` | ✓ | | | |
| `platform.outbox.manage` (see and restart failed background work) | ✓ | | | ✓ |
| `platform.audit.read` (the audit trail and its settings) | ✓ | | | ✓ |
| `platform.audit.manage` (switch the audit trail, set how long it is kept) | ✓ | | | |
| `inventory.warehouses.read` | ✓ | ✓ | ✓ | ✓ |
| `inventory.warehouses.write` | ✓ | | ✓ | |
| `inventory.stock.read` (stock receipts, adjustments, balances) | ✓ | ✓ | ✓ | ✓ |
| `inventory.stock.write` (post stock receipts and adjustments) | ✓ | | ✓ | |

Every endpoint without an explicit policy still requires an authenticated user with a valid `tenant_id` (the fallback policy). Only health probes and, in development, the OpenAPI document and its UI are anonymous.

---

## 3. Modules

The system is a **modular monolith** ([ADR-0001](adr/0001-modular-monolith.md)): one deployable, with modules that own their tables and talk to each other only through public contracts.

```
┌─────────────┐   ┌──────────────┐   ┌─────────────┐   ┌──────────────┐
│   Catalog   │   │  Inventory   │   │    Sales    │   │  Invoicing   │
│ items       │◄──│ warehouses   │◄──│ customers   │◄──│ invoices     │
│ (VAT, price)│   │ ledger       │   │ orders      │   │ credit memos │
│             │   │ reservations │   │ shipments   │   │ e-invoicing  │
└─────────────┘   └──────────────┘   └─────────────┘   └──────┬───────┘
                                                              │ outbox
        Platform: tenancy · auth · number series · outbox     ▼
                  · idempotency · auditing            ┌──────────────────┐
                                                      │ e-invoice        │
                                                      │ simulator (HTTP) │
                                                      └──────────────────┘
```

| Module | Owns | BC equivalent |
|---|---|---|
| **Catalog** | Items: SKU, name, unit price, VAT rate, unit of measure, blocked flag; units of measure; VAT exemption reasons | Item, Unit of Measure, VAT Clause |
| **Inventory** | Warehouses, inventory ledger entries, balances, reservations | Location, Item Ledger Entry, Reservation Entry |
| **Sales** | Customers, payment terms, sales orders and lines, posted shipments and their reversals | Customer, Payment Terms, Sales Header/Line, Posted Sales Shipment |
| **Invoicing** | Posted invoices, credit memos, e-invoice submissions | Posted Sales Invoice, Posted Sales Cr. Memo |
| **Platform** | Company information, bank accounts, number series, outbox, idempotency keys, audit trail | Company Information, Bank Account, No. Series, Change Log |

---

## 4. Domain model

### 4.1 Catalog
- **Item**: `Id`, `TenantId`, `Sku` (unique per tenant; input is trimmed and stored in upper case, as in a Business Central Code field), `Name`, `UnitPrice` (decimal, RSD), `VatRate` (`Standard` 20%, `Reduced` 10%, `Exempt` 0%), `VatExemptionReasonId` (required for `Exempt`, refused for the other rates, BR-23), `UnitOfMeasureId` (required, BR-25; BC: Base Unit of Measure), `HasLedgerEntries` (its unit is fixed, BR-28), `IsBlocked`, `CreatedAt`, `UpdatedAt`.
- **UnitOfMeasure** (BC: Unit of Measure): `Id`, `TenantId`, `Code` (what the tenant calls it, such as `kom`: at most 10 characters, unique per tenant, stored as written, fixed once created), `OfficialCode` (a code of UN/ECE Recommendation 20 such as `H87`, 2 or 3 characters; BC: International Standard Code), `CreatedAt`, `UpdatedAt`, `RowVersion`. Entered by whoever enters items (`/api/catalog/units-of-measure`), never deleted (BR-25).
- **VatExemptionReason** (BC: VAT Clause): `Id`, `TenantId`, `Code` (an official code such as `PDV-RS-25-2-3a`, at most 30 characters, unique per tenant, fixed once created), `Category` (the official VAT category: `Z`, `E`, `R`, `O`, `OE` or `SS`, BR-23), `TextSr` and `TextEn` (what an invoice says about it, at most 500 characters each), `CreatedAt`, `UpdatedAt`, `RowVersion`. Entered by finance (`/api/catalog/vat-exemption-reasons`), never deleted.

### 4.2 Inventory
- **Warehouse**: `Id`, `TenantId`, `Code` (A-Z and 0-9, at most 10 characters, unique per tenant, fixed once created; input is trimmed and stored in upper case, as in a Business Central Code field), `Name`, `IsBlocked` (BR-17: `POST /warehouses/{id}/block` and `/unblock`, like items and customers not version-checked).
- **InventoryLedgerEntry** (append-only, [ADR-0004](adr/0004-append-only-inventory-ledger.md)): `Id`, `TenantId`, `ItemId`, `WarehouseId`, `EntryType` (`Receipt`, `PositiveAdjustment`, `NegativeAdjustment`, `Shipment`, `ShipmentReversal`), `Quantity` (signed, decimal with 3 decimals), `DocumentType`, `DocumentNo`, `PostedAt`, `PostedBy` (the user name from the access token).
- **InventoryBalance** (projection, updated in the same transaction as the ledger): `TenantId`, `ItemId`, `WarehouseId`, `OnHand`, `Reserved`, `RowVersion`. `Available = OnHand − Reserved`.
- **PostedReceipt** + lines: an immutable record of a stock receipt: `No` (RCPT series), `WarehouseId`, `PostedAt`, `PostedBy`; each line has `LineNo`, `ItemId`, item snapshot (SKU, name) and `Quantity`. Posting it writes one `Receipt` ledger entry per line and the balances in the same transaction.
- **PostedAdjustment** + lines: an immutable record of stock found or lost outside any other document (BC: an Item Journal with positive and negative adjustments): `No` (ADJ series), `WarehouseId`, `Reason` (required, at most 200 characters: an adjustment has no outside document to explain it), `PostedAt`, `PostedBy`; each line has `LineNo`, `ItemId`, item snapshot (SKU, name), `EntryType` (`PositiveAdjustment` or `NegativeAdjustment`) and `Quantity` (always positive). Posting it writes one ledger entry per line, signed by its entry type, and the balances in the same transaction; a shortage refuses the whole document (BR-03).
- **Reservation**: `Id`, `TenantId`, `ItemId`, `WarehouseId`, `SalesOrderLineId`, `Quantity`, `CreatedAt`. At most one per order line. A partial shipment lowers its quantity, a full one removes it, and a reversal raises it or adds it again (BR-35). A balance's `Reserved` is the sum of its reservations and changes in the same transaction.

### 4.3 Sales
- **Customer**: `Id`, `TenantId`, `No`, `Name`, `TaxId` (PIB, 9 digits, checksum validated), `RegistrationNo` (matični broj, 8 digits), `Address` (street and number), `PostalCode`, `City` (BR-22), `Email`, `Language` (`sr` or `en`, optional: the language of the customer's printed documents; without one they are in Serbian. BC: Language Code), `PaymentTermsId` (optional), `IsBlocked`.
- **PaymentTerms** (BC: Payment Terms): `Id`, `TenantId`, `Code` (A-Z and 0-9, at most 10 characters, unique per tenant, fixed once created), `Name`, `DueDays` (0 to 365), `CreatedAt`, `UpdatedAt`, `RowVersion`. Entered by finance (`/api/sales/payment-terms`), never deleted.
- **SalesOrder**: `Id`, `TenantId`, `No`, `CustomerId`, customer snapshot (name, tax id, registration number, address with postal code and city, language), `PaymentTermsCode` and `PaymentDueDays` (a copy of the customer's payment terms; others can be given to the order with `PUT /api/sales/orders/{id}/payment-terms` and `If-Match` until it is `Invoiced` or `Cancelled`, else `409`, code `sales.order_finished`), `WarehouseId`, `Status` (`Draft`, `Released`, `PartiallyShipped`, `Shipped`, `Invoiced`, `Cancelled`), `OrderDate` (today's date in Belgrade when none is sent, as Order Date comes from the work date in Business Central; a draft's date can be changed with `PUT /api/sales/orders/{id}` and `If-Match`), `NetAmount`, `VatAmount`, `GrossAmount` (stored, so the list can show them; calculated from the lines, with VAT per rate, BR-10, and changed in the same transaction as the lines), `CreatedAt`, `UpdatedAt`, `RowVersion` (covers the lines too: every change of a line also changes the order's row, so the order has one `ETag`). Built so far: creating a draft (`POST /api/sales/orders`), reading one with its lines, its lines, and the list without lines (newest first, cursor `?after=<id of the last order seen>&limit=`); a blocked customer (BR-11) or warehouse (BR-17) gets no new order (`409`, codes `sales.customer_blocked` and `inventory.warehouse_blocked`), and neither does a customer with an incomplete address (BR-22; `409`, code `sales.customer_incomplete`); releasing a draft, reopening, cancelling, posting shipments and reversing them, closing the remainder and posting invoices (§5).
- **SalesOrderLine**: `Id`, `LineNo` (one more than the highest on the order; other lines are never renumbered), `ItemId`, item snapshot (SKU, name), `UnitOfMeasureCode` and `UnitOfMeasureOfficialCode` (the item's unit, copied when the line is added, BR-25), `Quantity` (3 decimals), `UnitPrice` (the item's price unless another one is agreed and sent), `VatRate` and `VatPercent` (the category's name and its rate; snapshots taken when the line is added), `VatExemptionCode`, `VatExemptionCategory`, `VatExemptionTextSr` and `VatExemptionTextEn` (the item's reason, copied at the same moment, BR-23), `NetAmount`, `VatAmount`, `GrossAmount`, `QuantityShipped`, `QuantityClosed` (given up by closing the remainder or cancelling the order, BR-16, or returned after the remainder was closed, BR-35; together with what was shipped never more than `Quantity`, which the database checks too, a check constraint), `QuantityInvoiced` (how much of `QuantityShipped` is on posted invoices, BR-05). `QuantityToInvoice` = `QuantityShipped − QuantityInvoiced`, calculated and not stored. `QuantityOutstanding` = `Quantity − QuantityShipped − QuantityClosed`: what is still to be shipped, calculated too; every answer with the order's lines carries both, so a client does not repeat the calculation. Lines of a draft are changed one at a time with the order's `If-Match`: `POST /api/sales/orders/{id}/lines`, `PUT` and `DELETE` on `/lines/{lineId}`; each answers with the whole order. `PUT` changes the quantity and the price; another item is another line. At most 100 lines (`409`, code `sales.too_many_lines`).
- **PostedShipment** + lines: an immutable record of what left the warehouse: `No` (SHIP series), `SalesOrderId`, `SalesOrderNo`, customer copy (id, name, tax id, address with postal code and city), `WarehouseId`, `PostedAt`, `PostedBy`; each line has `LineNo`, `SalesOrderLineId`, `ItemId`, item copy (SKU, name) and `Quantity`. The copies are taken from the order, not from the customer or the item as they are now. The shipment has its own, although the order has them too, because a posted document must not depend on a row that can change. Read with `GET /api/sales/shipments/{id}`, which also gives the `QuantityReversed` of every line, added up from the reversals.
- **PostedShipmentReversal** + lines ([ADR-0027](adr/0027-shipments-are-reversed-by-quantity.md)): an immutable record of goods of one shipment that came back: `No` (SHIPR series), `ShipmentId`, `ShipmentNo`, `SalesOrderId`, `SalesOrderNo`, `WarehouseId`, `Reason` (required, at most 200 characters), `PostedAt`, `PostedBy`; each line has `LineNo`, `ShipmentLineNo`, `SalesOrderLineId`, `ItemId`, item copy (SKU, name) and `Quantity` (positive). The customer is not copied: the shipment has it and never changes. Read with `GET /api/sales/shipment-reversals/{id}`.

### 4.4 Invoicing
- **PostedInvoice** + lines: immutable. `No` (INV series, gapless, [ADR-0009](adr/0009-document-numbering.md)), `PostingDate`, `SalesOrderId`, `SalesOrderNo`, seller copy (name, tax id, registration number and address with postal code and city, from the company information of that moment), customer copy (id, name, tax id, registration number, address with postal code and city, language) taken from the order, `PaymentTermsCode` (from the order), `DueDate` (BR-20), `NetAmount`, `VatAmount`, `GrossAmount`, `PostedAt`, `PostedBy`. Each line has `LineNo`, `SalesOrderLineId`, `ItemId`, the order line's copy of the item (SKU, name) and its unit of measure (BR-25), `UnitPrice`, `VatRate`, `VatPercent` and the reason for an exemption (BR-23), and its own `Quantity` and `NetAmount`; it has no VAT amount, because VAT is calculated for the whole invoice (BR-10). Read with `GET /api/invoicing/invoices/{id}`.
- **PostedInvoiceVatAmount**: the net amount and the VAT of an invoice's lines with one rate (BC: VAT Amount Line). The invoice's amounts are their sums.
- **PostedInvoiceLineShipment**: how much of an invoice line each posted shipment delivered: `ShipmentId`, `ShipmentNo`, `ShippedAt`, `Quantity`. The server divides the line's quantity over the shipments of its order line, the oldest first; together they are the line's quantity.
- The status of the e-invoice is not a field of the invoice. It changes after posting, so it lives only in `EInvoiceSubmission`, and the posted invoice stays immutable.
- **PostedCreditMemo** + lines ([ADR-0025](adr/0025-credit-memos-correct-a-posted-invoice.md)): immutable, corrects one invoice. `No` (CM series, gapless), `PostingDate`, `InvoiceId`, `InvoiceNo`, `InvoicePostingDate`, `SalesOrderId`, `SalesOrderNo`, `Reason` (required, at most 200 characters), seller copy (from the company information of that moment), customer copy (from the invoice), `NetAmount`, `VatAmount`, `GrossAmount` (positive, with the VAT per rate, BR-10), `PostedAt`, `PostedBy`. Each line has `InvoiceLineId`, `InvoiceLineNo`, `Kind` (`Quantity` or `Price`), `Quantity`, `UnitPrice` (what is credited for one unit), `NetAmount`, and the invoice line's copy of the item, its unit, VAT and exemption. A line of the kind `Quantity` also names the shipments whose goods are not charged any more, the newest first. Read with `GET /api/invoicing/credit-memos/{id}`.
- **EInvoiceSubmission** (BC: E-Document): `Id` (the id of the submitted invoice or credit memo), `Kind` (`Invoice`, `Cancellation`, `CreditNote`, BR-33), `InvoiceId` and `InvoiceNo` (the invoice, or the one that is corrected), `CreditMemoId` and `CreditMemoNo` (empty for an invoice), `Status` (`WaitingForApiKey`, `Pending`, `Sent`, `Accepted`, `Rejected`, `Refused`, `Unanswered`, `Withdrawn`, `Cancelled`), `DecisionComment` (what the buyer wrote, BR-30), `SettledAt` and `SettledBy` (a person settled a credit note that did not succeed, BR-34), `RequestId`, `RequestMayHaveArrived`, `LastRequestAt`, `PausedSince` (since when it waits because SEF answers nobody, BR-29), `SalesInvoiceId` (the id SEF gave), `BankAccountNo` (the company's main account at the posting or, when there was none, at a later start), `RequestedBy`, `CreatedAt`, `UpdatedAt`, `RowVersion` (BR-27, [ADR-0021](adr/0021-e-invoice-submission.md)). Created with the invoice or the credit memo; those from before have none, and neither has a credit memo for an invoice that SEF never had ([ADR-0026](adr/0026-corrections-at-sef.md)).
- **EInvoiceStatusReading**: how far the tenant has read the decisions of its buyers: `NextDay`, `LastReadAt`, `Error`, `RowVersion`. At most one per tenant, created with the API key (BR-30, [ADR-0024](adr/0024-buyer-decisions-are-read-once-a-day.md)).
- **EInvoiceAttempt** (BC: E-Document Log): one attempt to send it, or a person's confirmation that SEF does not have it: `SubmissionId`, `RequestId`, `RequestedBy`, `Outcome` (`Sent`, `Refused`, `NoAnswer`, `NotSent`, `ConfirmedNotReceived`), `HttpStatus`, `ErrorCode`, `Error`, `StartedAt`, `EndedAt`. Only added, never changed.
- **EInvoicingKey**: the API key with which the tenant's company signs in to SEF, encrypted, at most one per tenant. An Admin enters and replaces it (`/api/invoicing/e-invoicing-key`); it is never returned.

### 4.5 Platform
- **CompanyInformation**: `TenantId`, `Name`, `TaxId` (PIB), `RegistrationNo` (matični broj), `Address` (street and number), `PostalCode`, `City` (BR-22), `Logo` (optional), `CreatedAt`, `UpdatedAt`, `RowVersion`; key `TenantId`, so a tenant has exactly one. It names the company that issues the tenant's documents. The tenant itself is only the `tenant_id` in the access token; there is no operation that creates one, so the record is created by the first `PUT /api/platform/company` of an Admin, without `If-Match`. Every later `PUT` needs it (`428` without one, `412` for a stale one). Until then `GET` answers `404`. It is changed, never deleted. The logo (BC: Picture) is a PNG of at most 1 MB and 2000 x 2000 pixels, uploaded, replaced and removed by an Admin with `PUT` and `DELETE /api/platform/company/logo` and the company's `If-Match`; a file that is not one answers `400`. Only the picture is kept, saved as a new PNG without the texts and the colour profile of the uploaded file; the 1 MB limit applies to both. The company answers only whether it has one (`hasLogo`), the picture itself is `GET /api/platform/company/logo`.
- **BankAccount** (BC: Bank Account): `Id`, `TenantId`, `BankName`, `AccountNo` (18 digits, unique per tenant, BR-21), `IsMain`, `CreatedAt`, `UpdatedAt`, `RowVersion`. The accounts in dinars the company is paid to, entered and changed by an Admin (`/api/platform/company/bank-accounts`), never deleted. The first one is the main one; `POST /api/platform/company/bank-accounts/{id}/make-main` moves that to another account. In Business Central a sales document names its account; here every invoice is printed with the main one.
- **NumberSeries**: `TenantId`, `Code`, `Year`, `Prefix`, `Digits`, `LastNo`, `UpdatedAt`; key `(TenantId, Code, Year)`. The series where gaps are allowed are `CUST`, `SO`, `SHIP`, `SHIPR` (shipment reversals), `RCPT` (stock receipts) and `ADJ` (stock adjustments): a tenant's series is created with its default format on first use, and an Admin can change prefix and digits (`/api/platform/number-series`); their `Year` is 0. The series of invoices (`INV`) and of credit memos (`CM`) have no gaps and start at 1 every year ([ADR-0009](adr/0009-document-numbering.md)): one row per year, because at the turn of the year two years are in use at once. The year is the one of the document's date and is always part of the number, after the prefix (`INV-26-00001`). An Admin can change prefix and digits of a year only while it has no numbers (`PUT /api/platform/number-series/INV/2026`; `409`, code `platform.number_series_in_use`); a new year takes them over from the year before.
- **OutboxMessage** (BC: Job Queue Entry): `Id`, `TenantId`, `Type`, `Payload` (jsonb), `OccurredAt`, `Attempts`, `NextAttemptAt` (also the end of the lease while an attempt runs), `ProcessedAt`, `FailedAt`, `LastError`, `TraceParent` (the span that left it, [ADR-0028](adr/0028-traces-continue-through-the-outbox.md)) (BR-24, [ADR-0005](adr/0005-transactional-outbox.md), [ADR-0019](adr/0019-outbox-messages-are-leased.md)). `GET /api/platform/outbox/failed` lists the tenant's failed messages by cursor, newest first; `POST /api/platform/outbox/{id}/restart` gives one all its attempts again. Processed messages are deleted after 30 days, failed ones stay. The messages of today send e-invoices and corrections (BR-27, BR-33), read the decisions of one day and ask about one document (BR-30).
- **AuditEntry** (BC: Change Log Entry): `Id`, `TenantId`, `ChangedAt`, `Origin` (`Request`, `Background`, or `Database` for a change past the application), `UserId`, `UserName`, `DatabaseUser`, `TableName`, `RowId`, `ParentId` (the document of a line), `Action`, `Changes` (jsonb, the old and the new value per column). Written by triggers only (BR-36)
- **AuditSettings** (BC: Change Log Setup): `TenantId` (also the key), `IsEnabled`, `KeepMonths` (BR-37)
- **IdempotencyRecord**: `TenantId`, `Key`, `RequestHash`, `ResponseStatus`, `ResponseBody` (jsonb), `ResponseLocation`, `ResponseETag`, `CreatedAt`; key `(TenantId, Key)`. Written in the transaction of the work, only for a successful response, and never changed ([ADR-0015](adr/0015-idempotency-keys.md)).

---

## 5. Sales order lifecycle

```
              release                post shipment               post shipment
   Draft ─────────────────► Released ─────────────► PartiallyShipped ─────────► Shipped
     ▲   (reserves stock)      │                    (some quantity left)    (all shipped)
     └──────── reopen ─────────┘           close remainder ──────────────────────┤
         (removes reservations;                                                  │ post invoice
          only if nothing shipped)                                               ▼
                                                                             Invoiced
   Draft or Released ── cancel (removes reservations) ──► Cancelled         (all invoiced)
```

Invoices can be posted from `PartiallyShipped` and `Shipped` for whatever has been shipped but not yet invoiced. The order becomes `Invoiced` when no line has an outstanding quantity and every shipped quantity is invoiced. A credit memo that takes back a quantity makes an `Invoiced` order `Shipped` again (BR-31). A shipment reversal moves the order back too (BR-35; not in the drawing).

- **Draft**: lines can be added, changed and removed, except that a line that was shipped before stays (see Reopen). Nothing is reserved.
- **Release** (`POST /api/sales/orders/{id}/release`, with `If-Match`: what is released is what the user has seen): every line reserves its full quantity in the order's warehouse, all or nothing. If any line lacks available stock, the release fails, nothing is reserved, and the response says which items were short, with the available and the requested quantity (`409`, code `inventory.insufficient_stock`). The status and the reservations are saved in one transaction across Sales and Inventory ([ADR-0013](adr/0013-cross-module-transactions.md)). An order without lines (`sales.order_has_no_lines`), one that is not a draft (`sales.order_not_draft`) and one with a blocked customer, item (BR-11) or warehouse (BR-17) is refused with `409`, and so is one with a line whose unit is not the item's any more (`sales.unit_of_measure_changed`, BR-28). The customer, the items and the warehouse stay locked until the release is saved, so none can change in between ([ADR-0014](adr/0014-shared-row-locks-for-blocked-checks.md)).
- **Reopen** (`POST /api/sales/orders/{id}/reopen`, with `If-Match`): a released order goes back to Draft and its reservations are removed, in one transaction. Any other status is refused (`409`, code `sales.order_not_released`), so it is not allowed while anything shipped has not come back. A line that was shipped before cannot be removed from the draft (`409`, code `sales.order_line_was_shipped`); its quantity can be changed.
- **Post shipment** (`POST /api/sales/orders/{id}/shipments`, with `If-Match`): ships some or all of the reserved quantity per line. The lines and their quantities are always listed; there is no "ship everything", because a posted shipment cannot be changed. In one transaction across Sales and Inventory it writes a negative `Shipment` ledger entry, lowers `OnHand` and `Reserved`, raises `QuantityShipped`, and creates a `PostedShipment`. Whatever is not shipped stays reserved as a back order. Only a released or partially shipped order can be shipped (`409`, code `sales.order_cannot_be_shipped`). A blocked customer stops the shipment (`409`, code `sales.customer_blocked`) and stays locked until it is saved ([ADR-0014](adr/0014-shared-row-locks-for-blocked-checks.md)); a blocked item or warehouse does not.
- **Reverse a shipment** (`POST /api/sales/shipments/{id}/reversals`, with the order's ETag in `If-Match`, permission `sales.shipments.write`): takes goods of a posted shipment back into its warehouse (BR-35). It lists shipment lines by number with their quantities, and a `Reason`. In one transaction across Sales, Inventory and Invoicing it writes a positive `ShipmentReversal` ledger entry, raises `OnHand`, lowers `QuantityShipped` and creates a `PostedShipmentReversal`. While the remainder of the order is open, the quantity is outstanding and reserved again: the order becomes `PartiallyShipped`, or `Released` when nothing is delivered any more. After a closed remainder it moves to `QuantityClosed` and the stock is available: the order stays `Shipped`, becomes `Invoiced` when everything still delivered is invoiced, or `Cancelled` when nothing is. More than the shipment still has (`409`, code `sales.reversal_exceeds_shipment`) and goods that an invoice charges (`409`, code `sales.shipment_is_invoiced`) refuse all of it, with the lines and what can come back of them, and so does a balance that would be too large to store (`409`, code `inventory.quantity_out_of_range`). A blocked customer, item or warehouse does not stop it.
- **Close remainder** (`POST /api/sales/orders/{id}/close-remainder`, with `If-Match`, permission `sales.orders.write`): only from `PartiallyShipped` (otherwise `409`, code `sales.order_not_partially_shipped`), ends the back order. Every line's outstanding quantity moves to `QuantityClosed`, its reservation is removed, and the order becomes `Shipped`, or `Invoiced` when everything shipped is already invoiced (BR-16), in one transaction. Nothing is posted, and the order's amounts stay as ordered. A blocked customer, item or warehouse does not stop it, because it gives stock back.
- **Post invoice** (`POST /api/sales/orders/{id}/invoices`, with `If-Match`, permission `invoicing.invoices.write`): invoices some or all of what was shipped and is not invoiced yet. As with a shipment, the lines and their quantities are always listed. `PostingDate` is today's date in Belgrade unless an earlier one is sent (BR-19). In one transaction across Sales, Platform and Invoicing it raises `QuantityInvoiced`, takes the next number of the posting date's year and creates a `PostedInvoice`. More than is left to invoice refuses the whole invoice (BR-05). It is also refused while the tenant has not entered its company information (`409`, code `invoicing.company_information_missing`), because an invoice names its seller, and while the address of the company or of the order's customer is incomplete (BR-22; `409`, codes `invoicing.company_information_incomplete` and `invoicing.customer_incomplete`), when an exempt line on it has no reason or its reason no VAT category (BR-23; `409`, codes `invoicing.vat_exemption_reason_missing` and `invoicing.vat_category_missing`), when a line has no unit of measure (BR-25; `409`, code `invoicing.unit_of_measure_missing`), and when two reasons on it share a category (BR-26; `409`, code `invoicing.several_vat_exemption_reasons`). Goods whose correction SEF does not have yet are refused too (BR-34; `409`, code `invoicing.correction_not_confirmed`, with what can be invoiced of each line). A blocked customer does not stop it: the goods have already left. It also saves the submission of the e-invoice and, when the company has an API key, the message that sends it (BR-27).
- **Print an invoice** (`GET /api/invoicing/invoices/{id}/pdf`, permission `invoicing.invoices.read`): the posted invoice as a PDF in the language of its customer copy, Serbian (Latin script) or English, made on every request from the invoice's own copies and the current layout, and never stored ([ADR-0017](adr/0017-invoice-pdf-from-an-html-layout.md)). It shows the logo, the due date, the place of issue (the city of the seller), the seller with its bank account, the customer, the lines, the VAT per rate, the amount due, every reason for a VAT exemption with its code and the numbers of its lines (BR-23), and every charged shipment with its date, the date of supply. An invoice posted before these reasons existed is printed without them. The logo and the bank account are not part of the invoice's data: every invoice, also an older one, is printed with the company's current logo and its current main account (BR-21), so that no customer is sent to an account the company has left ([ADR-0018](adr/0018-invoices-print-the-current-logo-and-main-bank-account.md)). Only the fixed texts, the numbers and the dates follow the language; names are printed as they were entered.
- **Post credit memo** (`POST /api/invoicing/invoices/{id}/credit-memos`, with the order's ETag in `If-Match`, permission `invoicing.invoices.write`): takes back a part of a posted invoice or all of it (BR-31). It lists invoice lines by number, each with a `quantity` or a `priceReduction` for one unit; `PostingDate` is today's date in Belgrade unless an earlier one is sent. In one transaction across Sales, Platform and Invoicing it lowers `QuantityInvoiced`, takes the next number of the posting date's year and creates a `PostedCreditMemo`. More than is left of the invoice refuses all of it (`409`, code `invoicing.credit_exceeds_invoice`, with the lines and what is left of them), and so do a date before the invoice (`invoicing.posting_date_before_invoice`), an incomplete company address (BR-22; `invoicing.company_information_incomplete`), an e-invoice that does not allow it (BR-32; `invoicing.e_invoice_not_settled`, `invoicing.only_whole_invoice`) and an earlier credit memo of the invoice that the buyer rejected or that was cancelled at SEF (BR-34; `invoicing.credit_memo_rejected`). A blocked customer does not stop it. No goods move; they come back with the reversal of a shipment. When SEF has the invoice, the submission of the credit memo is saved too, with the message that sends it (BR-33).
- **Print a credit memo** (`GET /api/invoicing/credit-memos/{id}/pdf`, permission `invoicing.invoices.read`): made like the PDF of an invoice, from a layout of its own. It shows the logo, the number and the date of the invoice, the reason, the seller, the customer, the lines, the VAT per rate and the credited total.
- **Submit an e-invoice** (`POST /api/invoicing/invoices/{id}/e-invoice/submit`, permission `invoicing.invoices.write`): starts a submission that waits for the API key, was refused or got no answer; any other is refused (`409`, code `invoicing.e_invoice_not_waiting`), and so is one without an API key (`409`, code `invoicing.e_invoicing_key_missing`). It is sent in the background. After the posting of an invoice nobody has to do this, if the company has its key. `GET /api/invoicing/invoices/{id}/e-invoice` shows the submission with every attempt, `GET /api/invoicing/e-invoices` lists them by cursor, newest document first, also by status, those of credit memos too.
- **Confirm that SEF does not have an e-invoice** (`POST /api/invoicing/invoices/{id}/e-invoice/confirm-not-received`, permission `invoicing.invoices.write`): for an unanswered submission, after someone has looked at SEF. It is sent as a new one, with a new request id and, when it has no bank account, the current main one. Any other status is refused (`409`, code `invoicing.e_invoice_not_unanswered`), and so is one whose last request left less than two minutes ago (`409`, code `invoicing.e_invoice_sent_just_now`), and a company without an API key. The history keeps who confirmed it.
- **Check the status of an e-invoice** (`POST /api/invoicing/invoices/{id}/e-invoice/check-status`, permission `invoicing.invoices.write`): asks SEF now whether the buyer has decided, instead of waiting for the next morning (BR-30), and answers with the submission. Only for an invoice that SEF has (`409`, code `invoicing.e_invoice_not_sent`); one that is decided is not asked about again, except an accepted credit note, which can be cancelled at SEF (BR-34). `503`, code `invoicing.sef_does_not_answer`, and `502`, code `invoicing.sef_refused`, change nothing.
- **The e-invoice of a credit memo** (`/api/invoicing/credit-memos/{id}/e-invoice`): read, submitted, confirmed as not received and checked with the same addresses and the same answers as the one of an invoice. `404` when there is nothing to correct at SEF (BR-33).
- **Settle a credit memo** (`POST /api/invoicing/credit-memos/{id}/e-invoice/settle`, permission `invoicing.invoices.write`): finance confirms that a credit note that is `Rejected`, `Cancelled`, `Refused` or `Unanswered` is settled with the buyer (BR-34). Who did it and when is saved, and it is not sent any more. For anything else `409`, code `invoicing.nothing_to_settle`; for an unanswered one whose last request left less than two minutes ago `invoicing.e_invoice_sent_just_now`.
- **Cancel** (`POST /api/sales/orders/{id}/cancel`, with `If-Match`): only from Draft or Released, so with nothing shipped; otherwise `409`, code `sales.order_cannot_be_cancelled`. Every line's whole quantity moves to `QuantityClosed`, so nothing is outstanding, and all reservations are removed in the same transaction. The order and its amounts stay as they were ordered; no order is deleted, neither a cancelled nor an invoiced one. Final: a cancelled order cannot be changed, released or reopened. A blocked customer, item or warehouse stops neither reopen nor cancel, because they give stock back.

---

## 6. Business rules

Each rule has an id. Tests reference these ids in their names, so any rule can be traced to the tests that prove it.

| Id | Rule |
|---|---|
| **BR-01** | Ledger entries are never updated or deleted. Corrections are new entries. The database enforces it: the API's role may only read and insert ledger entries ([ADR-0012](adr/0012-database-roles-and-privileges.md)). |
| **BR-02** | `Available = OnHand − Reserved`. A reservation never makes `Available` negative, under any concurrency. The database refuses it too (a check constraint: `Reserved` is between zero and `OnHand`). |
| **BR-03** | `OnHand` never goes negative. A negative adjustment larger than the available quantity is refused (`409`, code `inventory.insufficient_stock`, with the items that fall short); the lines of one item in a document count together. The database refuses a negative `OnHand` too (a check constraint). |
| **BR-04** | Shipped quantity per line ≤ reserved quantity for that line. A shipment with a line above its outstanding quantity is refused whole (`409`, code `sales.quantity_exceeds_outstanding`, with the lines that exceed it). The database refuses to ship and close more than was ordered too (a check constraint). |
| **BR-05** | Invoiced quantity per line, less what was credited, ≤ shipped quantity for that line, less what came back (BR-35). An invoice with a line above what is left to invoice is refused whole (`409`, code `invoicing.quantity_exceeds_shipped`, with the lines that exceed it). The database refuses it too (a check constraint). |
| **BR-06** | Posted documents (stock receipts, adjustments, shipments, shipment reversals, invoices, credit memos) are immutable. Mistakes are corrected with a new document: an adjustment, a credit memo or a shipment reversal. The database enforces it: the API's role may only read and insert posted documents and their lines ([ADR-0012](adr/0012-database-roles-and-privileges.md)). |
| **BR-07** | Only a draft can be changed: a released order keeps its lines and its order date (`409`, code `sales.order_not_draft`). Reopen first. An order with something shipped can be neither changed nor reopened. Only the payment terms can be changed until the order is finished, as in Business Central: they change nothing about the goods, and another agreement is often noticed only at the invoice. A cancelled order stays as it is for good. |
| **BR-08** | Price, VAT rate, item name and customer data are copied onto the document when it is created. Later catalog changes do not alter existing documents. An invoice also copies the company information of its seller. |
| **BR-09** | Invoice and credit memo numbers are gapless and sequential per tenant per year (e.g. `INV-26-00001`). The year is the one of the document's date, and numbers need not follow the dates within it. All numbers of a year have one format. Order, shipment and customer numbers are unique but may have gaps. |
| **BR-10** | Money is `decimal` with 2 decimals, rounding `MidpointRounding.AwayFromZero`. A line's net amount is rounded, and a document's net amount is the sum of them. VAT of a document is calculated and rounded once per VAT rate, from the sum of the net amounts with that rate, as EN 16931 requires for e-invoices; gross is net plus VAT. An invoice for part of an order calculates its net amounts and its VAT from its own quantities, and no invoice settles the difference: together, the invoices of an order can differ from the order by a few para. The net amounts differ only when a quantity has decimals (1 kg at 10.01 invoiced as 0.5 and 0.5 is 5.01 and 5.01). An order line also shows its own VAT, for information: their sum can differ from the order's VAT by a few para. |
| **BR-11** | A blocked item cannot be added to an order (`409`, code `catalog.item_blocked`); a line added before can still be changed or, when it was never shipped, removed, but the order cannot be released while it has a blocked item (same code). A blocked customer cannot get new orders, releases or shipments, not even of an order released before the block (`409`, code `sales.customer_blocked`). An item blocked after the release does not stop the shipment: what was promised is delivered. What was shipped can be invoiced to a blocked customer too. Stock can still be received for a blocked item, because the ledger must match what is physically in the warehouse. |
| **BR-12** | An item or warehouse with ledger entries cannot be deleted, only blocked. |
| **BR-13** | Tenant isolation: no request can read or change another tenant's data. Another tenant's id answers `404`, never `403`, so ids from other tenants cannot be probed. An id in a request body answers `400` on its field, the same as an unknown id. |
| **BR-14** | Every state-changing `POST` accepts an `Idempotency-Key` header. Repeating the request with the same key and body returns the original response without repeating the effect. The same key with a different body, or on another endpoint, is `422` (code `platform.idempotency_key_reused`). A refused request is not remembered: it may be repeated with the same key. |
| **BR-15** | The `TaxId` (PIB) of a customer and of the tenant's own company must pass the official checksum. `RegistrationNo` must be 8 digits. |
| **BR-16** | After a partial shipment the outstanding quantity stays reserved (back order) until it is shipped or explicitly closed. Closing releases the reservation and can't be undone; a new order is needed for the rest. Cancelling an order closes the whole quantity of its lines, so a cancelled order has nothing outstanding. Each order has exactly one warehouse, set on the header. |
| **BR-17** | A blocked warehouse takes no new business: stock receipts, new sales orders and releases of drafts for it are refused (`409`, code `inventory.warehouse_blocked`). Stock adjustments and shipments of orders released before still post, so the ledger keeps matching the warehouse and a closing warehouse can be emptied. A warehouse with stock may be blocked. |
| **BR-18** | An item is on a sales order at most once: adding it again is refused (`409`, code `sales.item_already_on_order`), and the quantity of its line is changed instead. The database refuses a second line too (a unique index). |
| **BR-19** | An invoice is not dated in the future (`400`), nor before a shipment it charges (`409`, code `invoicing.posting_date_before_shipment`, with the earliest date). The date of a shipment is the day in Belgrade on which it was posted. |
| **BR-20** | An invoice is due on its posting date plus the days of the payment terms its order has at that moment. Without payment terms it is due on its posting date. Terms changed later do not change posted invoices. |
| **BR-21** | The number of a bank account has 18 digits (3 for the bank, 13 for the account, 2 for the control number) and a valid control number (ISO 7064 MOD 97-10); zeros in front of the middle part may be left out when it is written with dashes. A tenant that has a bank account has exactly one main account, which is printed on its invoices. |
| **BR-22** | The address of a customer and of the tenant's own company has three parts, all required: street and number, postal code (5 digits) and city. The country is always Serbia. A record from the time when the address was one text keeps that text as the street and has no postal code and city until it is changed. Until then the customer gets no new orders (`409`, code `sales.customer_incomplete`) and the company posts no invoices (`409`, code `invoicing.company_information_incomplete`). An order that was created without these parts cannot be invoiced (`409`, code `invoicing.customer_incomplete`). Releasing and shipping such an order is not refused: only orders from before this rule can lack the parts, and they should be cancelled and entered again. |
| **BR-23** | An item that is exempt from VAT has a reason, and an item with VAT has none. The reason is entered by finance: an official code of the Ministry of Finance for e-invoices, `PDV-RS-` and its numbers, of which only the form is checked, its official VAT category (`Z` exempt with and `E` without the right to deduct input VAT, `R` excluded from VAT, `O` and `OE` not subject to VAT, `SS` special schemes), and a text that names the provision of the VAT law in Serbian and in English. An order line copies the reason when it is added and the invoice copies it from the line, so later changes count only for new lines (BR-08). The printed invoice shows every reason with its lines, because article 42 of the VAT law requires it. The categories `AE10` and `AE20` (the customer owes the VAT) are not supported, because they carry a rate. Only data from before this rule can lack a reason or a category: such an item gets on no order until it has them (`409`, codes `sales.vat_exemption_reason_missing` and `sales.vat_category_missing`). For a line that is already on an order, the invoice takes a missing reason from the item, and a missing category from the item as long as it still has the same reason; without them it is refused (`409`, codes `invoicing.vat_exemption_reason_missing` and `invoicing.vat_category_missing`). The line keeps what its first invoice took, so later ones say the same. |
| **BR-24** | Work that has to happen after a posting (a call to another system) is saved as a message in the posting's transaction, so it exists exactly when the posting does. It is done at least once, in the background, for the tenant of the message. An attempt that fails is repeated after a growing pause; after 8 attempts (about 20 minutes) the message is failed. An attempt that could not be made for a reason outside the message does not count (BR-29). Finance or an Admin sees the tenant's failed messages with their last error and restarts them; only a failed message can be restarted (`409`, code `platform.outbox_message_not_failed`). |
| **BR-25** | An item has a unit of measure: the tenant's own code, which is printed next to the quantity on an invoice, and an official code of UN/ECE Recommendation 20 for e-invoices, of which only the form is checked. An order line copies both when it is added and the invoice copies them from the line, so later changes count only for new lines (BR-08). Quantities are never converted; when the unit of an item can change says BR-28. Only data from before this rule can lack a unit: such an item gets on no order until it has one (`409`, code `sales.unit_of_measure_missing`), and for a line that is already on an order the invoice takes the unit from the item and the line keeps it, or the invoice is refused when the item has none either (`409`, code `invoicing.unit_of_measure_missing`). That is the item's unit on the day of the first invoice: whoever changes it before then changes what the old line says. |
| **BR-26** | An invoice has at most one VAT exemption reason for every VAT category, because an e-invoice has one place for it. Reasons are told apart by their code; a text corrected between two lines does not make two of them. A category corrected between two lines is allowed too: every line keeps the category it copied (BR-08), and the reason then stands under both. An invoice with two is refused before it takes a number (`409`, code `invoicing.several_vat_exemption_reasons`, with the lines and their reasons); finance posts one invoice for each reason from the same order. |
| **BR-27** | Every posted invoice has a submission to SEF, created in the posting's transaction, and SEF gets the invoice at most once, unless a person wrongly confirms that it does not have it: a request that got no proper answer is repeated only with the same request id. An invoice is posted without an API key too, and its submission then waits until someone starts it. An invoice that SEF refuses is not sent again until someone starts it, with a new request id. A refusal after a request that got no answer does not say whether SEF has the invoice from that request, so it counts as unanswered and the request id stays. A request for which no connection could be made did not leave and is not such a request. For an unanswered invoice a person can confirm that SEF does not have it; it is then sent with a new request id ([ADR-0023](adr/0023-sending-stops-while-sef-does-not-answer.md)). Every attempt that ended is recorded with its outcome and who asked for it. The e-invoice says what the posted invoice says, with the main bank account from the moment of posting; when there was none, the one from the moment it is started, as long as no request may have arrived. |
| **BR-28** | An item keeps its unit of measure from its first ledger entry on, also when its stock is zero, because the entries hold only quantities (`409`, code `catalog.unit_of_measure_fixed`; [ADR-0022](adr/0022-items-know-that-they-were-posted.md)). An item without a unit can still get one. Before the first entry the unit can change; an order that already has a line in the old one is not released until the line is removed and added again (`409`, code `sales.unit_of_measure_changed`). |
| **BR-29** | While SEF does not answer (three requests in a row got no answer), no e-invoice of any tenant is sent; at most once a minute one request finds out whether it answers again, and an invoice whose request failed waits 2 to 10 minutes for its next one. No attempt counts meanwhile, so the invoices are sent by themselves afterwards, however long it took. Until then the submission shows since when it waits. A refusal is an answer. Reading what the buyers decided (BR-30) waits in the same way, but on its own: when only one kind of request fails, the others go on. |
| **BR-30** | What the buyers decided is read once a day for every company with an API key, the morning after: a sent invoice becomes `Accepted` or `Rejected`, with the buyer's comment, and stays so unless it is cancelled (BR-33, BR-34). Missed days are read too, at most 28 days back, and an open invoice from before them is asked about by itself; a day that could not be read is tried again the next day, and `GET /api/invoicing/e-invoices/status-reading` shows until when it is read and why it failed. Finance can ask about one invoice at once. After a rejection nothing happens automatically. |
| **BR-31** | A credit memo takes back of an invoice line either a quantity or a part of the price of everything that is left on the line. Together, the credit memos of an invoice take back no more than its quantity, at the price that is left after earlier reductions, and a reduction never takes the whole price. Each rounds its own amounts, so their sum can differ from the invoice by a few para (BR-10). A credited quantity can be invoiced again, at the price of the order. It is dated from the invoice's posting date to today, and says why the invoice is corrected ([ADR-0025](adr/0025-credit-memos-correct-a-posted-invoice.md)). |
| **BR-32** | What can be credited depends on the e-invoice: nothing while it is not known whether SEF has it (`Pending`, `Unanswered`, or waiting for a key after a request that got no answer); only the whole invoice, with one credit memo, until the buyer has accepted it (`WaitingForApiKey`, `Refused`, `Sent`, `Rejected`); anything when it is `Accepted`, and for an invoice from before e-invoicing. An invoice that SEF does not have is not sent any more once it is credited: its submission becomes `Withdrawn`, for good. |
| **BR-33** | SEF learns of every credit memo for an invoice that it has, by a submission that is created in the posting's transaction and works as the one of an invoice (BR-27, BR-29). A credit memo for the whole invoice cancels the invoice at SEF: the buyer decides nothing, and both submissions become `Cancelled`. One for a part is sent as a credit note that names the invoice, and the buyer accepts or rejects it (BR-30). SEF does not recognise a repeated cancellation, so after a refusal it is asked whether the invoice is cancelled, and that decides ([ADR-0026](adr/0026-corrections-at-sef.md)). |
| **BR-34** | A credited quantity can be invoiced again only when SEF has the correction: the invoice is `Cancelled`, or the credit note is `Sent` or `Accepted`. Other goods do not wait, except those that were shipped instead of credited ones that came back (BR-35): until SEF has the correction, no more can be invoiced than what is delivered beyond the old invoice. When the buyer rejects the credit note after such goods were invoiced, goods shipped later wait in the same way until the case is settled. Nothing waits when SEF never had the invoice. While a credit note is `Rejected` by the buyer, or `Cancelled` because someone cancelled it at SEF, its invoice cannot be credited further and its quantity cannot be invoiced again, until a person confirms that the case is settled. A credit note that SEF refused or did not answer can be settled too. |
| **BR-35** | Goods of a posted shipment come back with a shipment reversal, in any quantity: together, the reversals of a shipment take back no more than it took out. What an invoice charges of that shipment comes back only after a credit memo. What came back waits for the order again and is reserved for it at once; when the order's remainder was closed (BR-16), it is closed too and the stock is available. Nothing blocked stops a reversal, and it says why the goods are back ([ADR-0027](adr/0027-shipments-are-reversed-by-quantity.md)). |
| **BR-36** | Every change of master data, settings and sales orders is recorded with the user, the time, and the old and the new values; of stock, posted documents and e-invoice submissions, every change made past the application. The content of secrets and pictures is not recorded, only that it changed. Admin and Finance read the trail, and the application can neither change nor delete an entry ([ADR-0030](adr/0030-the-database-records-changes.md)). |
| **BR-37** | The trail is on until an Admin switches it off for the whole tenant. Entries are kept for 12 months, or for as long as an Admin chooses, from 6 to 120 months, and are then deleted. Every change of these settings is recorded, also while the trail is off. |

---

## 7. API

- REST over HTTPS, JSON, ASP.NET Core minimal APIs grouped per module: `/api/catalog/...`, `/api/inventory/...`, `/api/sales/...`, `/api/invoicing/...`.
- **Commands as actions** where the action is a business operation, not a field update: `POST /api/sales/orders/{id}/release`, `/reopen`, `/cancel`, `/close-remainder`, `/shipments`, `/invoices`, `POST /api/sales/shipments/{id}/reversals`.
- **Errors** are RFC 9457 Problem Details, with a stable `code` extension (e.g. `inventory.insufficient_stock`) and the business rule id where one applies.
- **Optimistic concurrency** on documents: responses carry an `ETag`; updates require `If-Match` and answer `412` on a mismatch. Actions without `If-Match` (block, unblock and making a bank account the main one) are repeated after a concurrent change, and answer `409`, code `platform.concurrent_update`, when every attempt meets one.
- **Idempotency**: a `POST` may carry an `Idempotency-Key` of 1 to 100 characters (BR-14, [ADR-0015](adr/0015-idempotency-keys.md)). Every state-changing `POST` accepts it. A repeat returns the original response, also when `If-Match` is no longer current.
- **Rate limit** per user ([ADR-0029](adr/0029-rate-limit-per-user.md)): 100 requests at once and 20 a second for as long as needed. A request over it gets `429`, code `platform.too_many_requests`, with `Retry-After` in seconds.
- **Pagination**: cursor-based (`?after=...&limit=...`) on lists that grow (ledger, documents); offset-based elsewhere.
- **OpenAPI** document generated by ASP.NET Core and browsable with Scalar. `.http` files covering the main flows are planned; none exist yet.
- **Versioning**: URL prefix `/api/v1` once a frontend consumes the API (phase 4). Until then there is no versioning, deliberately.

---

## 8. Phases

Each phase ends with something that runs, is tested and can be shown. A phase is done only when its acceptance criteria pass in CI (phase 4 names two checks made by hand).

### Phase 1: Foundation

**Done (2026-11-14).** Items and customers are the phase 1 features; the acceptance criteria below are covered by the integration tests and were checked from a fresh clone.

- Solution structure, modules, architecture tests that enforce module boundaries.
- `docker compose up` starts PostgreSQL, Keycloak (with an imported realm, two tenants and seeded users) and the observability dashboard; the API runs on the host with `dotnet run`.
- Auth: JWT validation, `tenant_id` and role claims, permission policies.
- Tenancy: tenant resolved from the token, EF Core global query filters, `TenantId` on every row.
- Catalog: item CRUD. Sales: customer CRUD with PIB validation.
- Number series, Problem Details, OpenAPI + Scalar, health checks.
- CI: build, architecture tests, integration tests on PostgreSQL via Testcontainers.

**Acceptance:** a user of tenant A cannot see or change any item or customer of tenant B (tested on every endpoint). CI is green. A fresh clone runs with `docker compose up` and one documented command.

### Phase 2: Inventory and sales orders

**Done (2026-12-26).** The acceptance criteria are covered by `BR02_parallel_releases_never_make_available_negative` (20 releases, stock for 8) and by the reconciliation at the end of the receipt, adjustment and shipment tests (`Ledger_and_balances_reconcile`, `BR03_parallel_negative_adjustments_never_take_the_stock_below_zero`, `BR02_BR03_parallel_shipments_and_releases_of_the_same_items_keep_the_balances_exact`). An order was taken from release to its closed remainder on a fresh clone.

- Warehouses, receipt and adjustment journal, append-only ledger, balance projection.
- Sales orders: draft, lines, release with reservation, reopen, cancel, post shipment (partial, with back order), close remainder.
- Optimistic concurrency on balances ([ADR-0008](adr/0008-stock-reservation-concurrency.md)); ETag/If-Match on orders.
- Idempotency keys on all state-changing `POST`s.

**Acceptance:** a test fires N parallel releases for more units than exist; exactly the stock-covered ones succeed, and `Available` is never negative (BR-02). Ledger and balance always reconcile: a test sums the ledger and compares it with the balances.

### Phase 3: Invoicing and e-invoicing

**Done (2026-12-30).** The acceptance criteria are covered by `BR24_BR27_BR30_with_30_percent_failures_every_invoice_arrives_once_and_gets_its_decision` (25 invoices) and by the parallel tests of the numbers (`BR09_parallel_postings_of_which_some_are_rolled_back_leave_no_gap`, `BR09_parallel_postings_of_which_some_fail_leave_no_gap_and_no_duplicate`). On a fresh clone, over HTTP and with the simulator at its start rates of failures, one order was taken from its shipment through the invoice, the buyer's approval and a credit memo to a shipment reversal, and the invoice of another was cancelled.

- Post invoice (partial allowed), gapless numbering, invoice PDF.
- Transactional outbox and a background dispatcher.
- E-invoice simulator ([ADR-0020](adr/0020-e-invoice-simulator.md)): a separate small service with the API of SEF, configurable latency and rates of refused requests and lost answers, and a simulated buyer who approves or rejects later. *Built.*
- Submission of posted invoices to it as UBL ([ADR-0021](adr/0021-e-invoice-submission.md)): idempotent, with a timeout and retries with jitter, every attempt recorded, with a circuit breaker for an outage ([ADR-0023](adr/0023-sending-stops-while-sef-does-not-answer.md)). *Built.*
- Reading what the buyer decided ([ADR-0024](adr/0024-buyer-decisions-are-read-once-a-day.md)): once a day for every company, and at once for one invoice. *Built.*
- Credit memos ([ADR-0025](adr/0025-credit-memos-correct-a-posted-invoice.md)), for quantities and for prices, with their PDF, sent to SEF as a cancellation or a credit note ([ADR-0026](adr/0026-corrections-at-sef.md)). *Built.*
- Shipment reversal ([ADR-0027](adr/0027-shipments-are-reversed-by-quantity.md)), of any quantity that is not invoiced. *Built.*

**Acceptance:** with the simulator failing 30% of requests, every posted invoice ends `Accepted` or `Rejected` with no duplicate submissions (tested with 25 invoices, half of the failures before and half after the work was done). Invoice numbers have no gaps under parallel posting (tested).

### Phase 4: Production readiness and a client

**In progress.** The steps, in this order:

1. **Traces and metrics:** one trace across HTTP → database → outbox → simulator ([ADR-0028](adr/0028-traces-continue-through-the-outbox.md); *built*); two metrics, the orders released and the time from the posting of a document until SEF has confirmed it (*built*); the tenant id and the user id in the logs (§9; *built*).
2. **Load test, first run** with Locust ([load/README.md](../load/README.md); *built*, run on 2026-12-31), before the protection of step 3 and over the documents of a year, 100,000 orders. It looks for the limit first and then holds one rate below it. It set the limit on the API's connections: 30 for one copy of the API, below what PostgreSQL accepts, so that requests under load wait for a connection instead of failing. From its numbers came the speed limit of the second run: at 40 orders a second, held for a minute three times, 95% of the requests are answered within 100 ms each time (29 to 51 ms in the first run). Among its scenarios are many releases of the same item, for the retries of [ADR-0008](adr/0008-stock-reservation-concurrency.md), and parallel invoices of one tenant, which wait for each other ([ADR-0009](adr/0009-document-numbering.md)).
3. **Protection:**
   - Rate limiting per user ([ADR-0029](adr/0029-rate-limit-per-user.md); *built*).
   - Audit trail: who did what and when, with the old and the new values of a change (BC equivalent: Change Log), on until an Admin switches it off for the whole tenant (BR-36, BR-37, [ADR-0030](adr/0030-the-database-records-changes.md); *built*). Posted documents record who posted them in either case.
   - PostgreSQL row-level security as a second tenant guard ([ADR-0031](adr/0031-row-level-security.md); *built*).
4. **Load test, second run,** the same as the first but with the protection on and the rate limits above its load (*done*, 2026-12-31). At 40 orders a second, 95% of the requests were answered within 39 to 66 ms, so the speed limit is kept. The README publishes the numbers of both runs, so the difference is visible.
5. **Demo data** (*built*): `src/MiniErp.DemoData`, a program that fills the two demo companies through the API, each step as the user whose job it is, so what it writes passes every rule. It can run again: it adds what is missing and changes nothing.
   - Alfa gets an API key for e-invoicing (BR-27), units of measure, items, customers, a warehouse and stock to work with (§9), and an order in every state of the normal flow: draft, released, partially shipped, shipped, invoiced.
   - Beta gets the same kinds of records, only a few of each, and one draft.
   - The orders are written only for a company that has none, when nothing they need is blocked or incomplete and `MAIN` has enough stock; otherwise the program says why not and goes on. When a run is interrupted while it writes them, or the API refuses one for another reason, the next run does not add the rest.
6. **Unit tests of the domain** (§9; *built*), before the UI: the status a sales order gets from every action, the rounding of VAT (BR-10) and the check of a PIB (BR-15).
7. **A small Angular + TypeScript UI** ([ADR-0032](adr/0032-angular-for-the-ui.md)) with an API client generated from OpenAPI, under the prefix `/api/v1` (§7). It takes one order all the way: draft, release, shipment, invoice, status of the e-invoice. Orders, posted shipments and posted invoices have separate screens, and the posted ones are read-only; an invoice shows the status of its e-invoice and its PDF. Master data is chosen, not entered. How the screens look and behave is in the [UI guidelines](ui-guidelines.md).
   - The login is on the server: the browser gets a cookie and never the token. A separate program, `MiniErp.Web`, serves the UI, holds the sessions and forwards requests to the API; a request that can change something needs a header that another site cannot send (CSRF). Every login asks for the password ([ADR-0035](adr/0035-every-login-asks-for-the-password.md)). Decided in [ADR-0033](adr/0033-login-on-the-server.md); *built*, without the UI it will serve.
   - The whole system starts with one command, in containers: PostgreSQL, Keycloak, the migrator, the API, the e-invoice simulator and the UI. The demo data is written then too, without the .NET SDK. Development stays with `dotnet run`. Our own programs are in a second file, `compose.app.yaml`, because [ADR-0020](adr/0020-e-invoice-simulator.md) keeps them out of `compose.yaml`. Decided in [ADR-0034](adr/0034-the-whole-system-in-containers.md); *built*, without the UI.
   - The texts are in Serbian and English, like the printed documents, and an error is translated by its `code`. The fields of a `400` have none today: the API gets codes for the fields that the screens use, beside the English text, with the limit when the text names one. A `412` and a `428` are translated by their number, because each means one thing. So is a `404`, except where it says that something was not entered or does not exist yet, like the company information or the e-invoice of an old invoice: there the screen says that.
   - Tests: most of them of functions (amounts and dates by language, errors, which actions a status allows, no missing translation), fewer of components, a few of the login and its cookie, a check in CI that the generated client fits the API, and one in a real browser that takes an order from its draft to the invoice at the simulator.
   - The reads its screens need and the API does not have yet, each added with the screen that uses it: lists of invoices and of shipments, the shipments and the invoices of an order, and for the order list a filter by status and a search by the beginning of the order's number or a part of the customer's name. The search is measured with the 100,000 orders of the load test.

A hosted demo on a free tier stays optional; whether it is made is decided at the end of the phase.

**Acceptance** (two checks are made by hand, as marked; everything else is to be tested in CI):
- Load test, by hand, because the speed of shared CI machines varies from run to run; its command is published. No request ends with a 5xx or is refused by the rate limiting, stock and what is available are never negative, every balance equals the sum of its ledger entries, and invoice numbers have no gaps and no duplicates. The second run also stays within the speed limit: 95% of the requests within 100 ms at 40 orders a second.
- One trace connects the request that posts an invoice, its database work, the outbox message and the request at the simulator. The logs of a request carry the tenant id and the user id. Releasing an order and submitting an invoice change their metrics.
- A client over the rate limit gets 429.
- The unit tests of step 6 pass.
- The browser never gets a token, and a request from another site that would change something is refused.
- Every text of the UI exists in Serbian and in English, and the generated client fits the API.
- In a real browser, one order goes from its draft to an invoice that the simulator has.
- The whole system starts in containers with one command.
- The audit trail holds the user, the time, and the old and the new values of a change. Only an Admin can switch it, and a switch is recorded also while the trail is off.
- As the application role, a raw SQL query without a tenant filter returns no row of another tenant. The outbox dispatcher, which serves every tenant ([ADR-0019](adr/0019-outbox-messages-are-leased.md)), is the exception: a function in the database gives it only the next message ([ADR-0031](adr/0031-row-level-security.md)).
- Fresh clone, by hand: the demo data is usable within a minute of the start, and with the simulator running one order is taken in the UI from its draft to an invoice that the simulator has.

### Later, optional
- Reads for screens of the stock: lists of stock receipts and adjustments, the ledger entries of an item, and the item's SKU and name and the warehouse's code on a balance.
- A Business Central (AL) extension that sends customers or orders into this system: a bridge between the two.
- Reporting read models (stock valuation, sales per customer) with plain SQL.
- VAT rates as data: one table of rates per VAT category with a date from which each applies, so a change in the law is entered ahead and takes effect by itself. Today the rates are constants in the Catalog module, and document lines keep a copy of the rate (BR-08).
- Transfers between warehouses: one posted document that moves stock out of one warehouse and into another (two ledger entries in one transaction).
- A requested delivery date on sales orders.
- Closing periods: a range of dates in which documents may be posted, like Allow Posting From and To in Business Central, so that nothing is posted into a year whose books are closed.
- Advance payments: an advance invoice in its own series when the customer pays, deducted on the final invoice. It needs a record of payments, which the system does not have.
- A company's own invoice layout: an Admin uploads an HTML layout that replaces the standard one for that company, and can remove it again ([ADR-0017](adr/0017-invoice-pdf-from-an-html-layout.md)).
- VAT groups of customers and items, as in Business Central: the rate and the reason for an exemption then depend on both, which export needs. Today the rate is on the item.
- More than one number series per kind of document, for example one for domestic and one for foreign customers.

---

## 9. Non-functional requirements

| Area | Requirement |
|---|---|
| **Testing** | Business rules are covered by tests whose names carry the rule id. Every endpoint has integration tests against real PostgreSQL (Testcontainers). Concurrency rules (BR-02, BR-09) have parallel tests. No mocks of the database. A new rule that can be decided from its input alone gets a unit test too; today the status of a sales order, the rounding of VAT and the check of a PIB have them. Whether an action is allowed in a status is decided by the endpoints and proven by the integration tests. |
| **Isolation** | Every tenant-scoped endpoint has a cross-tenant test (BR-13). |
| **Observability** | Structured logs carry the trace id, tenant id and user id; those of background work carry the tenant id and the id of the outbox message. OpenTelemetry traces and metrics. `/health/live` and `/health/ready`. |
| **Security** | No secrets in the repo: local secrets come from `.env` (git-ignored) with a committed `.env.example`. Dependencies, including transitive ones, are checked for known vulnerabilities on every restore by NuGet Audit (the .NET 10 SDK default for `net10.0`: `NuGetAuditMode` `all`, `NuGetAuditLevel` `low`), and `TreatWarningsAsErrors` turns a finding (`NU1901`-`NU1904`) into an error, so `dotnet restore` and `dotnet build` fail, locally and in the CI restore step. Checked 2026-11-15 with throwaway projects using the repository's `global.json` and `Directory.Build.props`: a direct and a transitive vulnerable package each failed restore and `build --no-restore` with `error NU1903`. |
| **Local start** | A fresh clone starts as a whole with Docker alone, by one command and with demo data (ADR-0034). Development needs Docker and the .NET SDK; there the demo data, written by one command, gives a working demo within a minute. |
| **Documentation** | README (what, why, how to run, architecture diagram); ADRs for every significant decision; this specification kept current. |

---

## 10. Technology (initial choices)

| Concern | Choice | Notes |
|---|---|---|
| Runtime | .NET 10 (LTS) | Supported until November 2028 |
| API | ASP.NET Core minimal APIs, built-in OpenAPI, Scalar UI | |
| Data | PostgreSQL 18, EF Core + Npgsql | [ADR-0002](adr/0002-postgresql-and-ef-core.md) |
| Auth | Keycloak (OIDC) in Docker, JWT bearer in the API; for the UI a login on the server, with the OpenID Connect handler of ASP.NET Core and YARP | [ADR-0006](adr/0006-keycloak-for-identity.md), [ADR-0033](adr/0033-login-on-the-server.md) |
| Resilience | The outbox for retries, an own circuit breaker (`SefCircuit`) | [ADR-0023](adr/0023-sending-stops-while-sef-does-not-answer.md) |
| Background work | `BackgroundService` + PostgreSQL outbox | [ADR-0005](adr/0005-transactional-outbox.md), [ADR-0019](adr/0019-outbox-messages-are-leased.md) |
| Observability | OpenTelemetry → .NET Aspire dashboard (standalone container) | |
| Tests | xUnit, Testcontainers, `WebApplicationFactory`, Shouldly; NSubstitute when a unit test first needs a fake (not a dependency yet) | No FluentAssertions v8+ (commercial) |
| PDF | PeachPDF (HTML and CSS to PDF, in process), Fluid (Liquid templates), Noto Sans; tests read the PDF with PdfPig | [ADR-0017](adr/0017-invoice-pdf-from-an-html-layout.md) |
| UI | Angular (MIT), TypeScript (Apache 2.0) | Decided, not built yet; [ADR-0032](adr/0032-angular-for-the-ui.md) |
| Load test | Locust | MIT; runs as a container ([load/README.md](../load/README.md)) |
| CI | GitHub Actions | |

Every library is checked against [ADR-0007](adr/0007-free-dependencies-only.md) before it is added.

---

## 11. Resolved questions

| # | Question | Decision (2026-11-14) |
|---|---|---|
| 1 | Project name | `mini-erp`, namespace `MiniErp`. A descriptive name tells a reader what the project is at a glance. |
| 2 | Auth in phase 1 | Keycloak from day one, with an imported realm ([ADR-0006](adr/0006-keycloak-for-identity.md)). Auth is real from the first endpoint, and nothing needs reworking later. |
| 3 | Warehouses per order | One warehouse per order, on the header, like BC's default Location Code. Multi-warehouse orders are out of scope. |
| 4 | Partial shipments | Back order is the default: the unshipped remainder stays reserved for a later shipment. The remainder can be closed explicitly (§5, BR-16). |
| 5 | Where the status of an e-invoice lives (2026-12-28) | Only in `EInvoiceSubmission`, not on the posted invoice (§4.4). |

## 12. Open questions

None.
