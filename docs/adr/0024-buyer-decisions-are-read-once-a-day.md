# ADR-0024: The buyers' decisions are read once a day

**Status:** Accepted · **Date:** 2026-12-29

## Context
After SEF has an invoice, the buyer accepts or rejects it, usually days later. SEF does not call anyone; the seller has to ask. Its documentation offers two ways: the status of one invoice, and the list of everything that changed on one day. The list works only for a day that is over, and SEF keeps the changes for a month.

The outbox dispatcher is the only code that may work for every tenant ([ADR-0019](0019-outbox-messages-are-leased.md)).

## Decision
- **Every company reads the changes of a day once, the next morning at 4:00.** One request a day covers all its invoices.
- **Each reading leaves the message for the next one** in the outbox, in the transaction that saves what was read (`ReadStatusChangesHandler`). The first message comes with the company's API key. So nothing new works across tenants, and there is one message per company.
- **`EInvoiceStatusReading` remembers the next day to read.** Missed days are read one after another, at most 28 days back, because a month can be that short. When older days were missed too, each invoice that is still open since then is asked about by itself.
- **A day that could not be read is tried again the next day**, and `GET /api/invoicing/e-invoices/status-reading` shows why. The message does not fail, because without it nothing would be read any more: whatever goes wrong on the last attempt, the day is put off. During an outage the reading waits like the invoices do ([ADR-0023](0023-sending-stops-while-sef-does-not-answer.md)), and shows the reason.
- **Each request of SEF has its own circuit breaker** (`SefCircuits`). Every company reads the changes at the same hour; if only that request is down, invoices are still sent.
- **A person can ask about one invoice at once** (`POST .../e-invoice/check-status`), for an order that cannot wait until the morning. The answer comes in the same request.
- **After a lost answer the status of the invoice is asked for once**, by a message of its own. The buyer may have decided before we knew that SEF has the invoice, on a day that is read already. While SEF does not answer, `PausedSince` of the submission shows that this waits.
- **`Approved` and `Rejected` become `Accepted` and `Rejected`, and are final.** Every other status is ignored. Nothing happens automatically after a rejection.

## Alternatives considered
- **Asking about every open invoice, every few hours**: news arrives the same day, but the number of requests grows with the invoices, and an invoice without a decision is asked about for ever.
- **A timer that goes through all companies**: a second place that works across tenants, with its own leases and retries, which the outbox already has.
- **Only the action for one invoice**: no background work, but a rejection stays unnoticed until somebody thinks of asking.

## Consequences
- A decision is known the next morning, unless somebody asks.
- The documentation does not name the time zone of a day. We assume Belgrade. If SEF counted in UTC, changes in the first hour or two after midnight would be listed under the day before; they are not missed, because every day is read when it is over in both.
- One change that cannot be read makes the whole day unread, so that no decision is lost without a trace. If it stays unreadable, the reading stops at that day for up to 28 days, and its error is the only sign.
- A cancellation of an invoice at SEF is not read. What a credit memo does with it: [ADR-0026](0026-corrections-at-sef.md).
- When the database cannot save even that the day is put off, the message fails. Then the company's reading stops until someone restarts the message, which is listed with the failed ones.
- When SEF fails at the changes of the only company that asks, it looks like an outage: the day is tried again every 10 minutes, and `status-reading` shows the reason.
- When the process is killed during the last attempt, the handler cannot put the day off. The message fails, and has to be restarted too; `status-reading` does not show it.
- An outage is found out by each kind of request on its own.
- The check after a lost answer can fail for good, for example when the API key is refused for 20 minutes. The invoice then stays `Sent`; its message is among the failed ones, and `check-status` asks again.
- Stopping the API during the last attempt puts the day off to the next one.
- A company whose key was entered before this existed starts reading when the key is entered again.
