# ADR-0020: The e-invoice simulator is a separate service that follows the API of SEF

**Status:** Accepted · **Date:** 2026-12-28

## Context
E-invoices go to SEF, the e-invoice system of the Serbian tax administration. What has to be proven is that no invoice is lost or sent twice when that system is slow, refuses requests or loses its answers. SEF has a demo environment, but it cannot be told to fail, it needs an account and an API key, and so neither CI nor a fresh clone could use it.

The [documentation of its public API](https://www.efaktura.gov.rs/extfile/sr/8682/API%20dokumentacija_02.07.2026.pdf) (2 July 2026) says how a request is repeated safely: the sender gives every request a `requestId`, repeats a request that got no proper answer with the same id, and gets the answer of the first one.

## Decision
- **`MiniErp.EInvoiceSimulator` is a separate program** that mini-erp reaches only over HTTP. It shares no code with mini-erp (an architecture test checks every project) and runs with `dotnet run`, like the API.
- **It has the paths, parameters and names of SEF** for sending an invoice (`POST /api/publicApi/sales-invoice/ubl`) and reading its status (`GET /api/publicApi/sales-invoice`), and takes the invoice as UBL. It checks only that the basic fields are there. An invoice accepted here may still be refused by SEF.
- **It keeps the invoices in its own database** on the same PostgreSQL server, under its own role. Neither side can read the other's data. The promise about `requestId` must hold after a restart too.
- **It fails in two ways**, each with its own rate: it refuses a request before doing anything (503), or it carries the request out and cuts the connection instead of answering. The second is the one that makes duplicates. A slow answer comes after the work is done, so a sender that stops waiting has sent the invoice.
- **The buyer is simulated**: when an invoice is received, chance decides whether it will be approved or rejected and when. Until then a person can decide instead (`POST /simulator/invoices/{id}/approve` or `/reject`). A decision is final.
- **The behaviour changes while it runs** (`PATCH /simulator/settings`), so that an outage and the recovery can be shown. The configuration gives the values at the start, and a restart returns to them.
- **Where the documentation gives no answer, these are assumptions**: a second invoice with the same number from the same seller is refused, also after a rejection; another invoice (seller, buyer or number) under a used `requestId` is refused, where SEF may give the answer of the first one, because that would hide a lost invoice; a refusal is 400 with `Message` and `ErrorCode`; an unknown invoice is 404. Error codes that start with `Simulator` are not codes of SEF.

## Alternatives considered
- **Only the demo environment of SEF**: the real check of an invoice's content, but none of the failures can be ordered. It remains possible to send to it by hand, because the paths are the same.
- **JSON instead of UBL**, or an API of our own: less work now, but the format or the whole client would be written again for SEF.
- **Invoices in memory**: less code, but after a restart a repeated request would make a second invoice, which SEF promises not to do.
- **A container in `compose.yaml`**: one command starts everything, but it needs a Dockerfile and a new image after every change. `compose.yaml` holds only finished products.
- **Decisions only by chance, or only by hand**: chance cannot show a chosen case, and by hand an invoice waits for ever when nobody decides.

## Consequences
- The submission has to produce UBL, which makes that step larger.
- Passing against the simulator proves how mini-erp handles failures, not that SEF accepts its invoices. No document may say otherwise.
- The simulator has no authentication: it accepts every API key, and anyone who reaches it can change its settings. It is for development and tests only.
- A PostgreSQL volume created before this change needs its database and role added once (README, "Quick start").
