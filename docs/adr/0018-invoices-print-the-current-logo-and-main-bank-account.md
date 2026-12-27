# ADR-0018: Invoices are printed with the current logo and main bank account

**Status:** Accepted · **Date:** 2026-12-28

## Context
A posted invoice keeps its own copies of the seller, the customer, the items and the prices (BR-06, BR-08), and [ADR-0017](0017-invoice-pdf-from-an-html-layout.md) makes the PDF from them on every request. The company's logo and its bank account are printed too, and both can change after the invoice was posted. A company can have several accounts, one of them the main one (BR-21).

In Business Central a sales document has a Company Bank Account Code, which can be filled by currency and is copied to the posted invoice.

## Decision
- The logo and the bank account are **not copied** to the invoice. Every PDF, also of an older invoice, shows the company's current logo and its current main account. They are the only things on it that come from outside the invoice, besides the layout.
- The account is **not chosen** on the order or when the invoice is posted. The main one is printed.
- Everything else stays as ADR-0017 says: names, addresses, identifiers, amounts and dates come from the invoice.
- **Proof:** `BR21_the_pdf_has_the_current_main_bank_account_also_on_an_older_invoice` and `The_pdf_has_the_current_logo_of_the_company_also_on_an_older_invoice`.

## Alternatives considered
- **Copy the account to the invoice when it is posted**: a PDF made again would show the account the customer first received. But an invoice is often printed again because it is not paid yet, and it could then send the money to an account the company has closed or the bank has blocked. The better choice where a reprint must be identical to the original.
- **Choose the account for each invoice, as in Business Central**: needed when a company invoices in several currencies or has a customer pay to a particular account. Invoices here are in dinars only, so it would be one more field to fill with the same value.

## Consequences
- After a change of the main account every open invoice printed again already has the right one.
- A PDF made again can differ from the one the customer received, and the system does not record which account was on it. Nobody can prove it from the database.
- An invoice printed while no account is entered has no account on it.
- E-invoicing (phase 3) sends a document that is then registered outside the system. Which account it names has to be decided there; this record covers only the PDF.
