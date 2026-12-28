# ADR-0021: E-invoices are submitted through the outbox, with every attempt recorded

**Status:** Proposed · **Date:** 2026-12-28

## Context
A posted invoice has to reach SEF, which can be slow, refuse the invoice, or take it and lose the answer. The outbox ([ADR-0005](0005-transactional-outbox.md), [ADR-0019](0019-outbox-messages-are-leased.md)) does work after a commit at least once, so the submission must stand being repeated. SEF makes that possible: it answers a repeated `requestId` as it did the first time ([ADR-0020](0020-e-invoice-simulator.md)).

Every company signs in to SEF with its own API key. Whoever has the key can send invoices in the company's name.

## Decision
- **Posting an invoice creates its submission** in the same transaction, and a message in the outbox when the company has an API key. Without a key the invoice is posted all the same; its submission waits, visibly, until someone starts it. Entering the key starts nothing by itself. Invoices from before have no submission.
- **The kind of answer decides what happens next.** Accepted: the submission is `Sent` and keeps the id SEF gave. Refused in order (4xx, except 408 and 429): `Refused`, and not repeated, because the same request would get the same answer. Anything else (5xx, a cut connection, a timeout, an answer that cannot be read) means that nobody knows whether SEF has the invoice: the outbox repeats the request with the same `requestId`, and after its last attempt the submission is `Unanswered`.
- **A refusal after a lost answer is not a refusal of the invoice.** It judges the repeat (the API key was revoked or replaced, or the number is already taken by the first request), and SEF may have the invoice. The submission is `Unanswered` and keeps its `requestId`. That a request may have left is saved before it is sent, so this holds after a crash too. It is saved on its own, outside a shared transaction ([ADR-0016](0016-shared-transaction-for-several-writes.md)), because it has to be committed before the request.
- **A person starts what waits, was refused or got no answer** (`POST .../e-invoice/submit`). Only a refusal of the first request with a `requestId` gives the next one a new id.
- **Every attempt is a row in its own table**, with the time, the outcome, the status, the error of SEF and who asked for it. The application can only add them.
- **The invoice is sent as UBL built from the posted invoice's own copies**, so every attempt sends the same document. The bank account is not on the invoice, so the submission keeps the main one of the moment of posting. An invoice posted without one leaves the payment details out, and gets the account of the moment when someone starts it, as long as no request may have arrived. The delivery date is the last shipment the invoice charges.
- **The API key is in the database, encrypted** with ASP.NET Core Data Protection for its tenant. An Admin enters and replaces it; no answer and no log contains it. The encryption keys are in a folder outside the database (`DataProtection:KeyDirectory`), and outside development the API does not start without that setting. The key is sent only over https, or to this computer, and never follows a redirect.

This replaces one detail of ADR-0005, which names the invoice id as the idempotency key: SEF asks for a new `requestId` after a refusal, and the id of an invoice cannot change.

## Alternatives considered
- **Submitting in the request that posts the invoice**: the user sees the answer at once, but posting would fail or hang with SEF, and a lost answer would leave an invoice nobody follows.
- **Refusing to post without an API key**: no invoice waits unnoticed, but a missing key at SEF would stop the company from invoicing.
- **Repeating refused invoices automatically**: it helps when SEF refuses by mistake, but otherwise repeats the same mistake eight times and hides it for 20 minutes.
- **Only the last error on the submission**: one table less, but it does not show which problems are frequent or how many attempts an invoice took.
- **The API key in the configuration**: simpler and never in the database, but every new company and every new key would need a new deployment.
- **The API key unencrypted in the database**: nothing to lose, but any copy of the database would be enough to send invoices in the name of every company.

## Consequences
- The folder with the encryption keys must be kept, backed up and shared by all copies of the API. If it is missing, the attempts are repeated as after a failure, and then the submissions wait for the key. If it is lost, every company enters its key again. Its files are not encrypted by this project, so access to the folder must be limited.
- The PDF prints the company's current main bank account ([ADR-0018](0018-invoices-print-the-current-logo-and-main-bank-account.md)) and the e-invoice the one from the posting or, when there was none, from a later start. They differ after a change of the account.
- `Sent` means that SEF took the invoice, not that the buyer approved it. Reading that decision, and a circuit breaker for an outage, are the next step.
- A submission can stay `Unanswered` for good, for example when SEF has the invoice and knows the `requestId` only with the old API key. A person then has to look at SEF. We do not know whether SEF ties the two together; the simulator does.
- The same happens when the first attempt failed without reaching SEF and a later one is refused for a reason that could be corrected, such as a missing bank account: every request without an answer counts as one that may have arrived, so the request id and the document stay. A refused connection could be told apart from a lost answer; for now it is not. There is no action yet for a person who has checked that SEF does not have the invoice.
- An attempt cut off by a crash leaves no row; its repeat does.
- When an attempt fails for a reason of our own (a bug, the database), the submission stays `Pending` and the message fails after its last attempt. Finance finds it among the failed messages and restarts it there.
- The document follows the official UBL schema and the Serbian specification, but only SEF can tell whether it accepts it.
