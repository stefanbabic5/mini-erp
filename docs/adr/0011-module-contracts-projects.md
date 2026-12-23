# ADR-0011: Modules call each other through separate contracts projects

**Status:** Accepted · **Date:** 2026-12-23

## Context
[ADR-0001](0001-modular-monolith.md) says modules talk to each other only through small public contracts, in-process, and never reach into another module's internals or tables. Until now no module has needed another one. Phase 2 brings the first cross-module calls:

- A stock receipt must know that each item exists in the tenant (and whether it is blocked); items belong to Catalog.
- Sales orders will need an item's SKU, name, price, VAT rate and blocked flag from Catalog (BR-08, BR-11), and will reserve stock in Inventory (BR-02).

The architecture tests fail the build when a module's assembly references another module's assembly. A contract that lives inside the module's own project (the `MiniErp.<Name>.Contracts` namespace allowed so far) therefore cannot be used by anyone: referencing it means referencing the whole module.

## Decision
- A module that offers something to other modules gets a separate project, **`MiniErp.<Name>.Contracts`**, next to it under `src/Modules/`. It holds only public interfaces and immutable records (no logic, no EF Core, no ASP.NET Core) and references no other project.
- The module implements those interfaces with `internal` classes on top of its own `DbContext`, and registers them in `Add<Name>Module`. A consumer module references only the `.Contracts` project and receives the interface through dependency injection.
- Calls are in-process and synchronous, and they run in the caller's DI scope, so the tenant query filter applies inside the implementation. A contract never takes a tenant id as a parameter (BR-13).
- Contracts are shaped for the caller's need and work on sets where a caller has many ids (one query for all lines of a document, not one call per line).
- **Architecture tests** enforce it: a module may reference other modules' `.Contracts` assemblies but never their module assemblies; a `.Contracts` assembly references no module, no other `.Contracts` assembly and no EF Core.
- First contract: `MiniErp.Catalog.Contracts.ICatalogItems`, used by stock receipts to find items by id.

## Alternatives considered
- **Interfaces in `MiniErp.Platform`**: no new project, but Platform, so far shared infrastructure only (tenancy, security, number series), would collect the business vocabulary of every module, and every module would depend on all of it. Splitting a module out later would mean untangling Platform first.
- **No check for now**: the least code today, but stock receipts would accept unknown or another tenant's item ids, and those entries can never be removed from the append-only ledger ([ADR-0004](0004-append-only-inventory-ledger.md), BR-01). Sales orders need the same mechanism a few steps later, so postponing saves nothing.
- **Contracts inside the module's own project**: the consumer would have to reference the whole module, which the boundary rule exists to prevent.
- **Reading another module's tables with SQL**: forbidden by ADR-0001; it couples the schemas and bypasses the owning module's rules.
- **Events or messages between modules**: right for side effects that may happen later (the outbox, [ADR-0005](0005-transactional-outbox.md)), but a receipt or an order needs the answer before it writes anything.

## Consequences
- One more small project per module that offers contracts; the solution and the architecture tests list them.
- A module's dependencies on other modules are visible in its project file, as references to `.Contracts` projects.
- If a module is split out later, its `.Contracts` interfaces get an HTTP implementation and the callers do not change.
- Atomic operations across two modules (posting a shipment writes Sales and Inventory) are not solved by this decision; a contract call is a read or a separate write. That needs its own decision before shipments.
