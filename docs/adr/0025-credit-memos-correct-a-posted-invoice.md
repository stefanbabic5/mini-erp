# ADR-0025: Credit memos correct a posted invoice

**Status:** Accepted · **Date:** 2026-12-30

## Context
A posted invoice never changes (BR-06), so a mistake on it, a return of goods or a later discount needs a document of its own. Until now there was none: an invoice that the buyer rejected stayed as it was, and its order could not be invoiced again.

SEF has two ways to correct an invoice, and which one is possible depends on what the buyer has decided. An invoice can be cancelled whole (*storno*) while it is sent, accepted or rejected. A part of it is corrected with a document of its own, for an invoice that the buyer has accepted. That second condition is read from the name of an error code in the documentation of SEF (`UBLSourceInvoiceNotApproved`), not from a sentence that says it.

## Decision
- **A credit memo belongs to one invoice and lists what it takes back**: for an invoice line either a quantity, or a reduction of the price for one unit (BR-31). A return and a later discount are different things, and the document says which one it is.
- **A reduction of the price is of everything that is left on the line.** So one price holds for the rest, and a quantity credited later is worth what the customer still owes for it. A reduction never takes the whole price; the quantity is credited for that.
- **A credited quantity can be invoiced again.** It lowers `QuantityInvoiced` of the order line, and an `Invoiced` order goes back to `Shipped`. It is taken from the newest shipments of the invoice line, the opposite of what an invoice charges first, and the next invoice charges those shipments again, at the price of the order: a reduction belongs to the invoice it corrected, and is credited again on the new one when it still holds.
- **No goods move.** A credit memo is about money. Goods come back with the reversal of a shipment, a document of its own ([ADR-0027](0027-shipments-are-reversed-by-quantity.md)).
- **The state of the e-invoice decides what can be credited** (BR-32): nothing while it is not known whether SEF has the invoice; only the whole invoice until the buyer has accepted it; anything after that. An invoice that SEF does not have is credited whole and its submission is closed as `Withdrawn`, so it is never sent.
- **Its numbers have no gaps**, in a series of their own, `CM` ([ADR-0009](0009-document-numbering.md)).
- **It needs the ETag of the order.** Every invoice and every credit memo gives the order a new version, so two credit memos of one invoice cannot both be posted from the same view of it, and neither can a credit memo and an invoice.
- **It is printed from a layout of its own**, not from the invoice's with conditions in it. The two share only the code that fills a layout ([ADR-0017](0017-invoice-pdf-from-an-html-layout.md)).

## Alternatives considered
- **Only whole invoices can be credited**: the least code, and always possible at SEF, but a return of one piece would mean a new invoice for everything else, and a discount would be impossible to tell from a mistake.
- **Quantities only**: a later discount would have to be written as a returned quantity, which is not what happened, and the order would offer goods for invoicing that are already paid for.
- **A quantity and a price in one line**: one line would mean two corrections, and the order in which they apply would change the amount.
- **The order stays as it was**: simpler, but goods on an invoice with a mistake could never be charged again.
- **A quantity that is invoiced again keeps the reduced price**: the customer would not have to be given the reduction again, but a reduction entered by mistake could never be corrected, because the wrong price would come back with every new invoice. One order line would also need several prices on one invoice. With the price of the order both mistakes can be corrected with one more document.
- **A credit memo also returns the stock**: one step for a return, but a wrong price or a discount returns nothing, and stock would change with a document of finance.
- **Any credit at any time, SEF informed later**: the books here and at SEF would disagree whenever SEF refuses the correction.
- **One layout for both documents**: no repeated HTML, but every change of the invoice would have to be checked on the credit memo too.

## Consequences
- SEF has to be told about a credit memo, and the goods wait for it before they are invoiced again: [ADR-0026](0026-corrections-at-sef.md).
- An invoice that waits for the buyer can only be credited whole. For a part, the user waits for the acceptance.
- While SEF does not answer, an invoice that is on its way cannot be credited.
- Each document rounds its own amounts (BR-10), so the credit memos of an invoice, together, can differ from it by a few para.
- The seller on a credit memo is the company as it is now, the customer is the one of the invoice.
- A credit memo cannot be undone. A wrong one with a quantity is made good by invoicing the quantity again, and by crediting an earlier price reduction again on the new invoice, which nothing reminds of; a wrong reduction of the price has no correction of its own.
- A wrong credit memo of an e-invoice that was withdrawn does not bring the e-invoice back: the goods are invoiced again, and the new invoice is sent.
