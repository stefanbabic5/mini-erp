# ADR-0015: Idempotency keys are saved in the transaction of the work

**Status:** Proposed · **Date:** 2026-12-26

## Context
A client that loses the connection after sending a `POST` does not know whether the work was done. Sending it again can post the same stock receipt twice; not sending it can lose the receipt. BR-14 answers this with an `Idempotency-Key` header: a repeat with the same key and body returns the original response without doing the work again.

`If-Match` already stops a repeated action on an order, but it answers 412, which does not tell the client that its own first attempt succeeded. Stock receipts, stock adjustments and new orders have no such protection at all.

Three things have to be decided: when the key is written, which responses are remembered, and for how long.

## Decision
- **The key is written in the same database transaction as the work**, together with the response, as the last step before the commit. Either both exist or neither does, so a crash never leaves a key without its work or work without its key.
- **Only successful responses are remembered.** A refused request changed nothing, so it may be sent again under the same key and succeed, for example after stock has arrived.
- **Keys are kept without a time limit.** A record has `CreatedAt`, so a limit and a clean-up can be added later without changing existing data.
- The key is optional and belongs to the tenant. It is 1 to 100 characters long.
- The same key with another method, path or body answers `422`, code `platform.idempotency_key_reused`. `If-Match` is not compared: a client that lost the answer may have read the new version before it repeats the request.
- Two requests with one key at the same time: the primary key makes the second wait for the first. If the first commits, everything the second wrote is rolled back and it returns the first one's response; if the first is rolled back, the second goes on.
- **How it is built:** an endpoint filter in Platform looks the key up before the handler runs. The handler does its reads, its checks and the document number as before, and its writes in `CrossModuleTransaction` ([ADR-0013](0013-cross-module-transactions.md)), where it stores the response last. This changes one point of ADR-0013: an endpoint that accepts a key uses the component even when only one module writes, because Platform's record is the second participant.
- The response body is stored as `jsonb` ([ADR-0002](0002-postgresql-and-ef-core.md)), with the status, `Location` and `ETag`. A repeat returns the same JSON content; the order of the properties may differ.
- The application role may only read and insert records ([ADR-0012](0012-database-roles-and-privileges.md)).
- **Proof:** parallel requests with one key post once and all get the same answer; a posting whose key was taken by a transaction that commits first leaves nothing behind.

## Alternatives considered
- **Writing the key in its own transaction** (claim it before the work, add the response after it): one Platform component, and handlers hardly change. If the process stops between the work and the response, the outcome is unknown: the repeat can neither run nor be answered, and somebody has to check by hand.
- **One transaction around the whole handler, opened by the filter**: handlers would not change either. The document number and the calls to other modules' contracts use connections of their own, so every request would hold one connection while it waits for a second, and under load the pool could run out with every request waiting. Moving the number into the transaction instead would make all postings of a tenant wait for each other, which [ADR-0009](0009-document-numbering.md) accepts only for invoices.
- **Remembering refusals too**: the same key would always give the same answer. A client that was refused for lack of stock would need a new key once the stock arrives.
- **Keeping keys for a limited time**: the table stays small, and copies of customer data in stored responses disappear. It needs a clean-up job, and a repeat after the limit does the work again.

## Consequences
- A client may repeat any request that accepts a key until it gets an answer.
- Every handler that accepts a key stores its response itself. One that forgets works, but does not protect against repeats, so each such endpoint needs a test that repeats a request.
- The table grows with every request that carries a key, and holds copies of responses, which can contain customer data. Deleting a person's data would have to include it.
- A repeat returns the response as it was, not the current state of the document. A client that needs the current state reads it with `GET`.
- One more read and one more insert per request with a key; requests without a key pay neither.
