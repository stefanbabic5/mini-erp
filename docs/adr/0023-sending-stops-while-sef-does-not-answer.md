# ADR-0023: Sending e-invoices stops while SEF does not answer

**Status:** Accepted · **Date:** 2026-12-28

## Context
An outbox message has eight attempts, about 20 minutes ([ADR-0019](0019-outbox-messages-are-leased.md)). When SEF is down for longer, every waiting invoice uses them up and somebody has to start each one again, although nothing is wrong with any of them. Meanwhile every attempt can take the full 15 seconds of the timeout and holds up the messages of every tenant.

[ADR-0021](0021-e-invoice-submission.md) also left one case without a way out: the first request never reached SEF, a later one is refused for a reason that can be corrected, and because the first one counts as possibly arrived, the correction is never sent.

## Decision
- **A circuit breaker stops the requests of every tenant** when three requests in a row got no answer, however far apart. After a minute one request is let through; an answer lets the others follow, no answer means another minute. A refusal is an answer, and so is 429 (too many requests), which may be meant for one company. An error of our own, or a request that the time limit of the outbox cut off, says nothing about SEF and changes nothing.
- **An attempt during an outage does not count.** A handler can postpone its message (`OutboxPostponedException`): it comes back later with the same number of attempts. This holds for the request that finds out that SEF is still down too, so no invoice runs out of attempts in an outage of any length.
- **The outage is visible on the invoice**: `PausedSince` of its submission. Nothing fails, so without it nobody would notice.
- **An invoice whose request failed waits longer than the others**: as long as it has waited already, from 2 to 10 minutes. SEF may fail only at a few invoices, and those must not take every request.
- **The state is in the memory of each instance of the API**, not in the database. After a restart an invoice that was waiting keeps its attempts until SEF has answered somebody.
- **A request without a connection never left.** When the name cannot be resolved, or the connection or its encryption cannot be set up, the request does not count as one that may have arrived. A timeout, a cut connection and every status still do.
- **A person can confirm that SEF does not have an unanswered invoice** (`POST .../e-invoice/confirm-not-received`). It is then sent as a new one, with a new request id. The confirmation is a row among the attempts, with the name of the person. It is refused while a request may be on its way, which is until two minutes after the last one left.

This closes two gaps that ADR-0021 lists among its consequences. It replaces one sentence of its decision: not only a refusal of the first request gives a new request id, a person's confirmation does too. It also limits the first consequence of ADR-0019 to handlers that do not postpone.

## Alternatives considered
- **Counting the attempts that were skipped**: no change of the outbox, but after 20 minutes every invoice waits for a person, which is what the circuit breaker is meant to prevent.
- **The state in the database**: it survives a restart and all instances share it, but it is written by hand and costs queries, only to save a few requests after a restart.
- **The circuit breaker of Polly**, a finished library: it measures the share of failures in a window of time. The attempts of a single invoice are soon minutes apart, so in the first version, which used it, such an invoice did run out of attempts when the API restarted during an outage. It also takes an error of our own for a success. Counting failures in a row is one small class (`SefCircuit`).
- **Only the confirmation by a person**, or **only recognising a missing connection**: the first needs a person for cases the program can tell, the second leaves timeouts and 503 without a way out.
- **Asking SEF whether it has the invoice**: we found no way to search it by request id or invoice number in its documentation.

## Consequences
- A wrong confirmation can send an invoice twice. The simulator refuses a second invoice with the same number; whether SEF does is not known. The submission is then `Refused` although SEF has the invoice, and starting it again does not help; the attempts show the confirmation and the reason of the refusal.
- An invoice at which SEF always fails, while no other is sent, looks like an outage: it is tried again every 10 minutes for as long as that lasts, and `PausedSince` is the only sign.
- About ten or more invoices at which SEF always fails could still take every request while the others wait. A test holds it for four.
- After an outage an invoice that was tried during it can wait up to 10 minutes more.
- After a restart the outage is found out again, with three requests.
- An invoice that has used most of its attempts before an outage is found out can still run out of them.
- Several instances of the API each find out on their own.
