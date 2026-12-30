# ADR-0026: SEF learns of a credit memo as a cancellation or as a document of its own

**Status:** Proposed · **Date:** 2026-12-30

## Context
A credit memo corrects a posted invoice ([ADR-0025](0025-credit-memos-correct-a-posted-invoice.md)), and SEF has to learn of it, or the invoice stays valid there. SEF offers two ways, and they work differently:

- **Cancelling the invoice** (`POST /api/publicApi/sales-invoice/storno`). The buyer decides nothing. The request has no id, unlike the one that sends an invoice, so SEF does not recognise a repeated one: it refuses it, because the invoice is cancelled already.
- **A document that lowers the invoice** (*dokument o smanjenju*, a UBL `CreditNote`). It is sent like an invoice, with a request id, and the buyer accepts or rejects it.

Two questions follow. The credited goods can be invoiced again; if SEF does not have the correction by then, two valid invoices for the same goods stand there. And a buyer can reject the reduction, after which the books here and the buyer's disagree.

## Decision
- **The whole invoice is cancelled, a part is corrected with a credit note** (BR-33). Nothing is sent for an invoice that SEF never had.
- **One table holds the submissions of invoices and of credit memos**, with a `Kind` (`Invoice`, `Cancellation`, `CreditNote`). They share the statuses, the attempts, the start by hand, the pause during an outage and the reading of decisions. The key is the id of the submitted document, and every row names the invoice it is about.
- **What SEF says about the invoice decides whether it is cancelled.** A cancellation counts only when the answer names that status. When it is refused, SEF is asked for the status of the invoice: if it is cancelled, by an earlier request whose answer was lost or by a person at SEF, the cancellation has succeeded; if not, it is `Refused`. While SEF does not give the status either, the attempt is repeated.
- **Both sides end together.** The submission of the invoice and that of its cancellation become `Cancelled` in one save.
- **Credited goods are invoiced again only when SEF has the correction** (BR-34): the invoice is cancelled, or the credit note was received. Other goods of the same order do not wait, except those shipped instead of credited ones that came back ([ADR-0027](0027-shipments-are-reversed-by-quantity.md)). Which goods those are is counted by shipment.
- **A credit note that the buyer rejected stops its invoice** (BR-34): it cannot be credited further, and the goods of that credit memo cannot be invoiced, until finance confirms that the case is settled with the buyer. The confirmation is saved with the name and the time, and the status stays `Rejected`, because it says what happened at SEF.
- **A credit note that SEF refused can be settled in the same way**, when someone has corrected the invoice there by hand; it is then never sent. So can one that is `Unanswered`: SEF can have it and still refuse every repeat, e.g. after the API key was replaced. A refused cancellation is not settled but started again, because SEF says itself whether the invoice is cancelled.
- **A credit note that someone cancels at SEF corrects nothing any more.** It becomes `Cancelled`, found by the daily reading or by asking, and stops its invoice like a rejected one.
- **Cancellations have a circuit breaker of their own** ([ADR-0023](0023-sending-stops-while-sef-does-not-answer.md)), so that a failure of that one request does not stop the invoices.

## Alternatives considered
- **Goods can be invoiced again at once**: nobody waits, but while SEF is down, or when it refuses the correction, two valid invoices for the same goods stand there.
- **A credit note counts only when the buyer has accepted it**: the safest, but a buyer who does not answer would stop the goods for as long as they like, and the document is at SEF already.
- **A rejected credit note only shows its status**: the least code, but further credits would be calculated from an amount that the buyer does not agree with.
- **A rejected credit note is undone by itself**: the amounts would agree with SEF again, but a posted document never changes (BR-06), and it would need a second document that nobody decided on.
- **A table for each kind of document**: no columns that are empty for one of them, but the attempts, the outbox messages, the pauses and the daily reading would exist twice, and once more for every further kind.
- **A repeated cancellation is refused, so it counts as unknown**, as a refused repeat of an invoice does ([ADR-0021](0021-e-invoice-submission.md)): simpler, but every lost answer would need a person, although SEF can be asked.

## Consequences
- While SEF does not answer, credited goods cannot be invoiced again. The wait ends by itself when it does.
- Goods can be on two invoices when the buyer rejects the credit note, or someone cancels it at SEF, after they were invoiced again. The status shows it, and a person settles it.
- Settling is a person's word: nothing checks what was agreed. When an unanswered credit note is settled, its id at SEF is not known, so what the buyer decides about it later has to be followed there.
- A cancellation of an invoice that a person made at SEF is noticed only when a credit memo for that invoice is posted here (see [ADR-0024](0024-buyer-decisions-are-read-once-a-day.md)).
- Credit memos posted before this decision have no submission, so SEF was not told about them, and their goods can be invoiced at once.
- That SEF takes a credit note only for an accepted invoice, and refuses a second cancellation, is read from the names of its error codes. The simulator behaves so ([ADR-0020](0020-e-invoice-simulator.md)); no document was sent to the real SEF.
- The outbox messages of before keep the names of their fields, so messages that wait during the upgrade are still read.
