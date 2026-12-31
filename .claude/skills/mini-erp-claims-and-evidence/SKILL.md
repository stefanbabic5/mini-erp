---
name: mini-erp-claims-and-evidence
description: >
  The project rule "evidence over claims" for mini-erp: what the README, the
  specification, CLAUDE.md, a skill, a PR description or the GitHub repository
  description may claim, and which test, measurement or code proves each claim.
  Load this BEFORE editing the README's status note, "What is built in", "What works
  today", "Tests" or "Roadmap" sections; before writing that something works, is
  proven, is correct under concurrency or is isolated per tenant; before raising any
  number (parallel requests, ADR count); when a feature lands and a
  document should say so; when asked "can we say X", "is X true yet", "what does
  this project prove", "what is not built yet"; and when reviewing any text for
  overstatement. Covers the rule for a claim, the claim-to-proof table with the
  command that reproduces each proof, claims not allowed yet and what would unlock
  them, and how to word a claim. Document mechanics: mini-erp-docs-and-writing. Writing
  the tests that create proof: mini-erp-testing-and-qa.
---

# mini-erp claims and evidence

`CLAUDE.md` working agreement 4, "Evidence over claims", says: "The README, the
specification and every other document may only claim what a test, a measurement or
the code proves; something decided but not built is labelled as such." The README
repeats it: "This README only claims what the code and its tests show." This skill is
the ledger behind those sentences.

A reader who finds one claim that does not hold stops trusting the rest of the
documents. An honest "not built yet, here is the decision record" is worth more than
an overstated feature, and it keeps the next session from building on something that
is not there.

Terms, defined once:

- **Claim**: any statement about what the project does or proves, in the README, the
  specification, `CLAUDE.md`, a skill, a PR description, a commit message or the
  GitHub repository description.
- **Proof**: a test that fails when the claim is false, a measurement with its command
  and date, or code that can be pointed to.
- **Decided, not built**: there is an accepted ADR or a specification section, and no
  code.

## 1. The rule for a claim

A claim may be made when all four hold:

1. **It names something that exists on `main`**, not on a branch and not in the
   specification's later phases.
2. **It has a proof you can run or open today.** For behaviour: a named test. For
   "correct under concurrency": a parallel test on real PostgreSQL. For performance:
   a measurement (none exists yet). For structure: a file or a test over the assemblies.
3. **Its scope matches the proof.** "Customer numbers are unique under 50 parallel
   requests" is proven; "numbering is always correct under concurrency" is not.
4. **Its numbers come from a run**, with the date, or sit beside the command that
   reproduces them.

If a claim fails one of these, either narrow it until it passes, or label it:
"planned (phase 4)", "decided in ADR-NNNN, not built yet".

**The GitHub repository description is a claim too.** It is the first sentence a
visitor reads, and nothing in the repository checks it. On 2026-12-30 it reads:
"Multi-tenant ERP backend on .NET 10 and PostgreSQL that rebuilds how Business
Central posts documents. Phases 1 to 3 of 4 done: tenancy, inventory ledger, sales orders,
shipments, gapless invoices, credit memos, e-invoices sent to a simulator." Update it in the same step that marks a phase done in specification §8
and the README (changing it is a repository setting: the maintainer's go-ahead first), and
never let it name something that is only decided. Read it with
`gh api repos/stefanbabic5/mini-erp --jq .description`.

## 2. Claims that hold today, with their proof

Verified on 2026-11-15, updated 2026-12-30. Each proof can be rerun with
`dotnet test --project tests/MiniErp.IntegrationTests --filter-method "*<name>*"`
unless another command is given.

| Claim (README wording or equivalent) | Proof | Scope limit to keep in the wording |
|---|---|---|
| In a request the tenant comes only from the access token | `CurrentTenantContext` in `src/MiniErp.Platform/Security/TenantContext.cs`; `Token_without_tenant_answers_403`, `Token_with_invalid_tenant_answers_403` | |
| A query filter adds the tenant to every query | `TenantIsolationTests.BR13_queries_return_only_the_current_tenants_rows`, `Every_entity_of_every_module_is_tenant_owned` | raw SQL must filter itself |
| Writes to another tenant's rows are refused | `BR13_inserting_a_row_for_another_tenant_is_refused`, `BR13_changing_another_tenants_row_is_refused_even_past_the_filter`, `BR13_deleting_another_tenants_row_is_refused_even_past_the_filter` | |
| Another tenant's item, customer, warehouse or sales order answers 404 on every endpoint | `BR13_another_tenants_item_is_not_found_on_any_endpoint`, `BR13_another_tenants_customer_is_not_found_on_any_endpoint`, `BR13_another_tenants_warehouse_is_not_found_on_any_endpoint`, `BR13_another_tenants_order_is_not_found_on_any_endpoint_and_not_listed` | name the resources; see §3 for "every endpoint" |
| Secure by default: an endpoint needs an authenticated user with a tenant unless it opts out | `FallbackPolicy` in `SecurityRegistration.cs`; `Request_without_token_answers_401_as_problem_details` | |
| Endpoints require permissions; roles map to permissions in one place | `RolePermissions.cs`; `PermissionMatrixTests.Role_grants_exactly_the_permissions_in_the_matrix` (every role and permission pair); `EndpointPermissionTests` (every endpoint) | the listed exceptions in `EndpointPermissionTests` need no permission |
| Tokens with a wrong audience, an untrusted signing key or an expired lifetime are refused | `Token_for_another_audience_answers_401`, `Token_signed_with_an_untrusted_key_answers_401`, `Expired_token_answers_401` | do not add "issuer": the framework validates it, but no test sends a wrong issuer. Tests use a test issuer and key, not Keycloak |
| No lost updates: a stale version answers 412 | `Update_with_a_stale_etag_answers_412_and_keeps_the_other_change`, `Update_with_a_stale_etag_answers_412_and_without_one_428`, `Adding_a_line_with_a_stale_etag_answers_412_and_without_one_428`, `Changing_or_removing_a_line_with_a_stale_etag_answers_412_and_without_one_428` | `PUT` on items, customers, warehouses, the company, VAT exemption reasons (`An_update_changes_the_category_and_the_texts_but_not_the_code_and_needs_the_current_etag`), units of measure (`An_update_changes_the_official_code_but_not_the_code_and_needs_the_current_etag`), bank accounts (`An_update_changes_the_bank_and_the_number_and_needs_the_current_etag`), payment terms (`An_update_changes_the_name_and_the_days_but_never_the_code`) and draft sales orders, every change of an order line, and reopen, cancel, closing the remainder, shipments and their reversals, and invoices (`A_stale_etag_answers_412_and_a_missing_one_428` in the test class of each), credit memos (`A_credit_memo_needs_the_current_version_of_the_order`), and release (`Release_with_a_stale_etag_answers_412_and_without_one_428`); block, unblock and making a bank account the main one are not version-checked |
| 50 parallel requests get 50 distinct, consecutive numbers | `NumberSeriesTests.BR09_parallel_requests_never_get_the_same_number` | series where gaps are allowed (CUST, SO, SHIP, SHIPR, RCPT, ADJ); invoice numbers: the next row |
| Invoice numbers have no gaps: of 16 parallel postings 8 are rolled back and the other 8 get exactly the numbers 1 to 8 | `BR09_parallel_postings_of_which_some_are_rolled_back_leave_no_gap` (real invoices), `BR09_parallel_postings_of_which_some_fail_leave_no_gap_and_no_duplicate` (the series alone: 30 transactions, 10 rolled back) | per tenant and year of the posting date; numbers need not follow the dates |
| What was shipped is invoiced once: the same invoice sent 10 times in parallel is posted once, the rest answer 412 (BR-05) | `BR05_parallel_invoices_of_one_order_charge_it_once` | needs `If-Match` |
| A posted invoice can be downloaded as a PDF in Serbian or English, with Latin and Cyrillic letters | `InvoicePdfTests` (reads the text back from the PDF) | the tests check the text, the pages and the size of the logo, not the look; `HtmlToPdfTests` proves that a layout reads no file and requests nothing |
| An Admin uploads, replaces and removes the company's logo, and every invoice is printed with the current one | `CompanyLogoTests`, `The_pdf_has_the_current_logo_of_the_company_also_on_an_older_invoice` | PNG only |
| Every invoice is printed with the current main bank account, and a tenant with accounts has exactly one main one | `BankAccountTests`, `BR21_the_pdf_has_the_current_main_bank_account_also_on_an_older_invoice` | accounts in dinars only |
| An invoice names the reason for every line without VAT, and is refused without it | the `BR23_` tests in `VatExemptionOnInvoiceTests` | only the form of the official code is checked; invoices posted before BR-23 have no reason |
| Every invoice line names its unit of measure, and an invoice has one VAT exemption reason per category | the `BR25_` tests in `UnitOfMeasureTests` and `UnitOfMeasureOnInvoiceTests`, `BR26_two_reasons_of_one_category_are_refused_on_one_invoice_and_posted_on_two` | only the form of the official unit code is checked; quantities are never converted; older invoices have no unit |
| An item keeps its unit of measure once it was posted, and an order line in an older unit is not released | the `BR28_` tests in `FixedUnitOfMeasureTests` | the marking of items posted before the rule was checked by hand, not by a test |
| Module boundaries are enforced by tests; modules call each other only through contracts projects | `dotnet test --project tests/MiniErp.ArchitectureTests`, ADR-0011 | assembly references and public types; not SQL across schemas |
| A stock receipt writes ledger entries and the balance in one transaction; 20 parallel receipts for one item give a balance of exactly 20; every balance equals the sum of its ledger entries | `Parallel_receipts_for_the_same_item_add_up_exactly`, `Ledger_and_balances_reconcile`; for adjustments `BR03_parallel_negative_adjustments_never_take_the_stock_below_zero`, for shipments `BR02_BR03_parallel_shipments_and_releases_of_the_same_items_keep_the_balances_exact` | the counts of 20 are for receipts |
| The ledger and posted documents are append-only, enforced by the database: the API's role may only read and insert them; migrations run as the owner in a separate migrator | `DatabasePrivilegeTests` (`BR01_the_database_refuses_to_update_or_delete_ledger_entries`, `BR06_the_database_refuses_to_update_or_delete_posted_receipts`, `BR06_the_database_refuses_to_update_or_delete_posted_adjustments`, `BR06_the_database_refuses_to_update_or_delete_posted_shipments`, `BR06_the_database_refuses_to_update_or_delete_posted_invoices_and_credit_memos`, `The_application_role_has_exactly_the_expected_table_privileges`), ADR-0012 | posted receipts, adjustments, shipments and their reversals, invoices and credit memos are the only posted documents today; a database superuser can still change anything |
| Stock never goes below zero: 20 parallel negative adjustments against 10 units give exactly 10 successes and a balance of 0; the database refuses a negative balance too (BR-03) | `BR03_parallel_negative_adjustments_never_take_the_stock_below_zero`, `BR03_the_database_refuses_a_negative_balance` | adjustments only; releases: the row "No overselling" |
| Integration tests run the real API against real PostgreSQL in Docker | `tests/MiniErp.IntegrationTests/ApiFactory.cs` (Testcontainers, `WebApplicationFactory`) | |
| CI needs nothing but Docker; tests sign their own tokens | `.github/workflows/ci.yml`; `TestTokens.cs` | |
| PIB check digit and registration number are validated (BR-15) | `BR15_valid_pib_is_accepted`, `BR15_invalid_pib_answers_400`, `BR15_registration_number_must_be_8_digits`, `BR15_the_company_needs_a_valid_pib_and_registration_number` | customers and the tenant's own company |
| SKU and PIB are unique per tenant | `Duplicate_sku_in_the_same_tenant_answers_409`, `BR13_the_same_sku_in_another_tenant_is_allowed`, `Duplicate_pib_in_the_same_tenant_answers_409`, `BR13_the_same_pib_in_another_tenant_is_allowed_and_numbered_from_1` | |
| Items, customers and warehouses cannot be deleted through the API (no delete endpoint); they are blocked instead | `BR12_items_cannot_be_deleted`, `BR12_warehouses_cannot_be_deleted`, `Customers_cannot_be_deleted`, `BR11_block_and_unblock_change_the_flag` | a blocked customer gets no new order (`BR11_a_blocked_customer_gets_no_new_order`), a blocked warehouse no receipt and no new order (the `BR17_` tests); a blocked item cannot be added to an order (`BR11_a_blocked_item_cannot_be_added_until_it_is_unblocked`); a draft with any of the three blocked is not released (`BR11_BR17_a_draft_with_something_blocked_is_released_only_after_unblocking`) |
| Errors are RFC 9457 Problem Details with a stable `code` for conflicts | `Unknown_route_answers_404_as_problem_details`; the 409 tests read `code` | list the codes from the code: mini-erp-add-feature §6 |
| Readiness fails while PostgreSQL is unreachable, liveness stays up | `Readiness_probe_answers_503_when_postgres_is_unreachable_while_liveness_stays_healthy` | |
| A fresh clone runs in the way of development | PR #9 describes the fresh-clone check done on 2026-11-14; repeated on 2026-12-26 and 2026-12-30 at the end of phases 2 and 3; the pull requests that closed them list the steps | a manual check, not automated; repeat it (mini-erp-build-and-run §2) before repeating the claim after changes to compose or the quick start |
| No overselling: 20 parallel releases with stock for 8 give exactly 8 successes, and `Available` never goes below zero (BR-02, goal G2) | `BR02_parallel_releases_never_make_available_negative` | the test's numbers, not a throughput claim |
| Reopen and cancel give the reserved stock back exactly once, also in parallel with releases | `BR02_parallel_reopens_and_cancels_of_one_order_give_its_stock_back_once`, `BR02_parallel_releases_reopens_and_cancels_keep_the_balances_exact` | |
| The same partial shipment sent 10 times in parallel is posted once, the rest answer 412; shipments and releases in parallel keep the balances exact | `BR04_parallel_shipments_of_one_order_ship_it_once`, `BR02_BR03_parallel_shipments_and_releases_of_the_same_items_keep_the_balances_exact` | needs `If-Match` |
| Closing the remainder gives back only what the order had not shipped, for good; of a shipment and a closing at the same moment exactly one goes through | `BR16_closing_ends_the_back_order_of_every_line_and_gives_back_only_its_own_stock`, `BR16_a_closed_remainder_cannot_be_shipped_closed_again_reopened_or_cancelled`, `BR16_a_shipment_and_a_closing_at_the_same_moment_let_exactly_one_through`, `BR16_the_second_of_a_shipment_and_a_closing_waits_for_the_first_and_answers_412` | needs `If-Match` |
| A `POST` repeated with the same `Idempotency-Key` does its work once and returns the original response (BR-14) | `BR14_every_post_can_be_repeated_and_does_its_work_once` (every `POST`, one after the other), `BR14_repeating_a_posting_returns_the_original_response_and_posts_once`, `BR14_parallel_requests_with_one_key_post_once_and_all_get_the_same_answer`, `BR14_the_key_and_the_posting_are_saved_together_or_not_at_all` | in parallel only for receipts, adjustments, customers, order lines and releases (`BR14_parallel_requests_with_one_key_all_get_the_answer_of_the_one_that_did_the_work`) |
| An operation across Sales and Inventory is saved whole or not at all (ADR-0013) | `CrossModuleTransactionTests`, `BR02_a_release_that_lacks_stock_on_any_line_reserves_nothing_and_names_the_short_lines` | |
| A release and a block of its customer, item or warehouse wait for each other (ADR-0014) | `BR11_BR17_a_release_waits_for_a_block_in_progress_and_then_refuses`, `BR11_BR17_a_block_waits_for_a_release_in_progress` | releases; a shipment and a block of its customer too (`BR11_a_shipment_waits_for_a_block_of_the_customer_in_progress_and_then_refuses`, `BR11_a_block_of_the_customer_waits_for_a_shipment_in_progress`); creating an order, adding a line and posting a receipt read the flag without a lock |
| Work for after a commit is saved with it and done at least once in the background; 12 dispatchers empty an outbox of 60 messages and process each once (BR-24) | the `BR24_` tests in `OutboxTests` and `OutboxEndpointTests` | the handlers are the tests'; with a real one: the `BR27_` tests |
| A posted invoice is sent to the simulator and arrives there once, also when the answer is lost; a refused one is not repeated; every attempt is recorded (BR-27) | the `BR27_` tests in `EInvoiceTests` | the simulator, never SEF; not when a person wrongly confirms that SEF does not have it |
| With 30 % of the requests failing, each of 25 invoices arrives once and ends `Accepted` or `Rejected` (BR-24, BR-27, BR-30) | `BR24_BR27_BR30_with_30_percent_failures_every_invoice_arrives_once_and_gets_its_decision` | the simulator with one fixed random seed and one dispatcher |
| During an outage of SEF nothing is sent, no attempt counts, and the invoices are sent by themselves afterwards (BR-29) | the `BR29_` tests in `EInvoiceTests` (two hours, one invoice and six) | with a fake SEF and one instance of the API; a new instance finds the outage out again |
| The API key of SEF is saved encrypted and never returned | `The_api_key_is_entered_by_an_admin_saved_encrypted_and_never_returned` | whoever has the database and the folder of the encryption keys can read it |
| The e-invoices follow the UBL 2.1 schema | 392 invoices and 4 credit notes that the tests sent, with and without a bank account, were valid against the OASIS schema on 2026-12-30, and a damaged one was not | a manual check; repeat it after a change of `EInvoiceDocument` |
| Thirty-five ADRs, each with rejected alternatives | `ls docs/adr/` | |
| Credit memos never take back more than the quantity and the price that are left of an invoice, also when 10 are sent in parallel, and their numbers have no gaps (BR-09, BR-31) | the `BR31_` tests and `BR09_credit_memos_posted_in_parallel_have_no_gap_and_their_own_series` in `CreditMemoTests` | the amounts can differ from the invoice by a few para (BR-10) |
| The state of the e-invoice decides what can be credited (BR-32) | the `BR32_` tests in `CreditMemoTests` | the states are set in the database by the test; that SEF takes a correction only of an accepted invoice is read from the name of an error code |
| A credit memo cancels the invoice at the simulator or corrects it with a credit note, once, also when the answer is lost (BR-33); credited goods are invoiced again only when it is there (BR-34) | the `BR33_` and `BR34_` tests in `EInvoiceTests` (`EInvoiceCorrectionTests.cs`) | the simulator, never SEF; a buyer can still reject the credit note, or someone cancel it at SEF, after the goods were invoiced again |
| Goods of a shipment come back in full or in parts, never more than it took out and never what an invoice charges, also when requests are sent in parallel; the balances stay exact (BR-35) | the `BR35` tests in `ShipmentReversalTests` | needs `If-Match` |
| Free dependencies only, every package, image and tool with its licence listed | `Directory.Packages.props`, the comments in `compose.yaml` and the `Dockerfile`, `CLAUDE.md` "Repository layout" for `dotnet-ef` | Docker Desktop is a recorded exception (ADR-0010) |
| Dependencies, transitive ones included, are checked for known vulnerabilities, and a finding fails the build locally and in CI | NuGet Audit defaults for `net10.0` plus `TreatWarningsAsErrors`; checked 2026-11-15 with two throwaway projects (a direct and a transitive vulnerable `Newtonsoft.Json`) that failed restore and `build --no-restore -c Release` with `error NU1903` | the CI half was observed on 2026-12-22: PR #12's run failed at Restore with `error NU1903` for a transitive package (`Microsoft.Bcl.Cryptography` 10.0.2), fixed by a security pin. Repeat the probe after changing `global.json`, `Directory.Build.props` or any `NuGetAudit*` / `WarningsNotAsErrors` setting |
| OpenTelemetry logs, traces and metrics to a local dashboard | `ObservabilityRegistration.cs`; PR #4's manual check | the export itself has no automated test |
| One trace connects the posting of an invoice, its database commands, the outbox message and the request at the simulator (ADR-0028) | `One_trace_connects_the_posting_of_an_invoice_with_the_request_at_the_simulator`; `OutboxTraceTests` for repeated, postponed and planned work | work planned for later has a trace of its own |
| The browser never gets a token; a change without `X-CSRF: 1` or without a session never reaches the API; a copied cookie is worthless after the logout; every login asks for the password (ADR-0033, ADR-0035) | `WebLoginTests`, `WebSessionTests`, `WebTokenRenewalTests` | with stand-ins for Keycloak and the API; login and logout with the real Keycloak in the CI job `whole-system`, by a script and not a browser. There is no UI yet |
| The whole system starts with Docker alone, by one command, and a second start does no harm (ADR-0034) | the CI job `whole-system` with `deploy/app/check.sh` | on one machine, through HTTP and not a browser; not hosting |
| One command gives both demo companies data to work with, through the API, and can run again without changing anything | `DemoDataTests`; by hand on 2026-12-31 on an empty database: 14 s; the CI job `whole-system` runs it against the real Keycloak | |
| Under the load of load/README.md no request failed and the data stayed right | the two runs of 2026-12-31, before and with the protection of phase 4, `load/verify.sql`; the limit on connections: `ConnectionLimitTests` | by hand, not in CI; on one computer |
| Who changed what, when, and from which value is recorded, also when the row is changed past the application; the application cannot change or delete an entry (BR-36, BR-37, ADR-0030) | `AuditTrailTests` | not a protection from the owner of the database; nobody is warned; `updated_at` and the counters of number series are left out |
| PostgreSQL itself shows and changes only the rows of the connection's tenant, also for SQL without a filter (BR-13, ADR-0031) | `RowLevelSecurityTests` | a guard against faults in the code: whoever has the password of the application role can name any tenant, and the owner is not bound; four functions work for every tenant |
| A user over the rate limit gets 429 with `Retry-After`, and nobody else is refused (ADR-0029) | `RateLimitTests` | per copy of the API; not a protection against a flood from many addresses |
| The API measures the orders released and the time from the posting of a document until SEF has confirmed it | `MetricsTests`; `How_long_a_submission_took_is_measured_from_the_posting_over_all_attempts`, `Every_kind_of_document_is_measured_as_its_own`, `A_submission_whose_saving_is_repeated_is_measured_once` | the time contains every wait: for an API key, for a person, for the end of an outage |
| Every log entry of a request, also about an unhandled exception, carries the tenant id and the user id; one of background work the tenant id and the message id | `TelemetryIdentityTests` | entries written outside of a request and a message (start-up, the dispatcher itself) have neither |

## 3. Claims that are not allowed yet

What is decided but not built is tracked in mini-erp-architecture-contract §6; when a
row there gets code and a proof, the matching row here moves to §2. "Goal G2, G3, G4"
are the goals in specification §1.

| Do not say | Why not | What unlocks it |
|---|---|---|
| "Integrates with SEF", "SEF accepts the invoices" | the simulator checks only basic fields (ADR-0020) | an invoice accepted by the demo environment of SEF |
| "Handles N requests per second" as a property of the system | the load test ran on one computer that also ran the database and the test itself | say the numbers of load/README.md together with that computer, or measure on a server |
| "Every endpoint has a 404 cross-tenant test" (as an absolute) | number-series endpoints are keyed by code and are covered by a different test (`BR13_one_tenants_change_is_invisible_to_another_tenant`); `/api/platform/me` has no id | either say "every endpoint that takes an id", or word it per feature (the README does since 2026-11-15) |
| "The domain is covered by unit tests" | they cover three rules: the status of a sales order, the rounding of VAT, the check of a PIB (`tests/MiniErp.UnitTests`) | name what they cover |
| "Production-ready", "deployed", "used by" | it runs locally only; no hosting, no users | not a goal before phase 4, and then only what is true |
| "Complete ERP", or "e-invoicing" without naming the simulator | there is no purchasing, accounting or payments, and e-invoices go only to the simulator | never for the first; for the second an invoice accepted by the demo environment of SEF |
| The invoice PDF "meets the VAT law" or "has everything an invoice needs" | no test and no tax adviser has checked it against the whole law; say what it shows (specification §5) | a check of every item of article 42 by someone who may confirm it |
| "A Business Central clone/replacement" | it is modelled on how BC posts documents; it is not compatible with BC | never; say "modelled on" |

## 4. Wording a claim

| Instead of | Write | Why |
|---|---|---|
| "Fully tested" | "tests run on every pull request; a test that proves a business rule carries its id" | says what is checked; no document holds a test count (`dotnet test` prints it) |
| "Thread-safe numbering" | "a test fires 50 parallel requests and gets exactly 50 distinct, consecutive numbers" | states the proof |
| "Enterprise-grade multi-tenancy" | "tenant isolation by an EF Core query filter plus a SaveChanges guard, with a cross-tenant test per feature" | names the mechanism and the proof |
| "Implements optimistic concurrency" (for stock) | "optimistic concurrency on updates via ETag / If-Match; a release repeats its whole unit of work when the stock changed under it (ADR-0008)" | names the mechanism |
| "Uses microservices best practices" | "a modular monolith; architecture tests fail the build when a module references another" | accurate, and the ADR explains why not microservices |

Rules of thumb:

- Prefer the mechanism and the proof to an adjective.
- Use "decided (ADR-NNNN), not built yet" freely: pointing to the decision record is
  a legitimate statement about the design.
- A roadmap item is written as scope with a status (`next`, `planned`), never in the
  present tense.
- Counts go stale. Test totals are written only where a run is reported (a PR description),
  never in a document.

## 5. Before publishing a claim: checklist

- [ ] The thing is on `main` (`git log main --oneline -5`, not only on a branch).
- [ ] I can name the test, file or measurement, and I ran or opened it today.
- [ ] The wording does not reach past the proof's scope (§2, last column).
- [ ] Numbers come from today's run.
- [ ] Nothing from §3 slipped in through a summary sentence or the roadmap's tense.
- [ ] If the README changed, the maintainer has seen the diff (mini-erp-change-control §1, rule 2).

## When NOT to use this skill

| You need | Use |
|---|---|
| The README's structure, house style, ADR template | mini-erp-docs-and-writing |
| To create the proof (write the test) | mini-erp-testing-and-qa |
| The design decisions behind a claim | mini-erp-architecture-contract |
| To run the tests or the fresh-clone check | mini-erp-build-and-run §5 and §2 |

## Provenance and maintenance

Written 2026-11-15 against `main` at the end of phase 1 (PRs #1-#9), after a green
run; updated 2026-12-30 (end of phase 3). This skill goes stale faster than any other: every merged feature moves
rows from §3 to §2. Re-verify:

```bash
dotnet test                                              # every proof in §2 still passes
dotnet test --no-build --list-tests | grep -c "BR13"     # cross-tenant proofs still present
ls src/Modules/MiniErp.Invoicing                         # more than CreditMemos/, EInvoicing/, Invoices/, Migrations/ and Printing/? then revisit §3
ls docs/adr/ | wc -l                                     # ADR count (35 records + README on 2026-12-31)
grep -n "claims what the code" README.md                 # the README's own promise is still there
dotnet msbuild src/MiniErp.Api/MiniErp.Api.csproj -getProperty:NuGetAuditMode -getProperty:TreatWarningsAsErrors   # all / true, or the audit row in §2 no longer holds
gh api repos/stefanbabic5/mini-erp --jq .description     # the repository description (§1, last paragraph)
```
