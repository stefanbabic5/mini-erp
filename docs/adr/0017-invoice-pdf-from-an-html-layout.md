# ADR-0017: The invoice PDF is made on request from an HTML layout

**Status:** Accepted · **Date:** 2026-12-27

## Context
A posted invoice needs a printed form. Three questions have to be answered together: when the PDF is made, how its look is described, and which library makes it.

Companies differ in what they want their invoice to look like. A company may later need a layout that is very different from the standard one, also for the invoices it has already posted. Business Central works that way: a report renders the posted document with the layout that is chosen now.

[ADR-0007](0007-free-dependencies-only.md) limits the libraries. PDFsharp and MigraDoc, the usual free choice on .NET, moved from MIT to AGPL or a paid licence with version 6.5.0 (October 2026).

## Decision
- **Made on every request, never stored.** `GET /api/invoicing/invoices/{id}/pdf` reads the posted invoice and makes the PDF. The **data** cannot change, because the invoice keeps its own copies (BR-06, BR-08); the **look** is always the current layout. (The logo and the bank account: [ADR-0018](0018-invoices-print-the-current-logo-and-main-bank-account.md).)
- **The layout is one HTML file with CSS** (`Invoices/Pdf/InvoiceLayout.html`), with placeholders in Liquid, a small template language. It gets a model whose amounts and dates are already text (`InvoicePdfModel`), so a layout never calculates or rounds.
- **Fluid** (MIT) fills the layout. Every value is encoded as HTML, and a placeholder the model does not have is an error instead of an empty place.
- **PeachPDF** (BSD-3-Clause), pinned to an exact version, turns the HTML into a PDF inside the API's process, behind one class in Platform (`Printing/HtmlToPdf`). The library reads local files by default; that is switched off, and nothing is requested from the network. Tests cover both (`HtmlToPdfTests`), because a layout that comes from outside could otherwise print the server's files.
- **Noto Sans** (SIL Open Font License 1.1) is part of the assembly, so Latin and Cyrillic text looks the same on every machine, also in a container without fonts.
- **One standard layout** for now, with its fixed texts in one place (`InvoicePdfLabels`), so another language needs no other layout.

## Alternatives considered
- **Storing the PDF when the invoice is posted**: always the same file, but the database grows, a failure to print would stop a posting, and old invoices would keep an old layout.
- **Storing it on the first download**: the look would depend on when someone first clicked.
- **MigraDoc 6.2.4**, the last MIT version: fast and mature, but it gets no more fixes, one of its dependencies has to be overridden because of a known vulnerability, and every layout would be C# code.
- **QuestPDF**: free only below a yearly revenue, so it would need an exception to ADR-0007; layouts are C# code too.
- **Gotenberg** (Chromium in a container, MIT): the most faithful HTML, but a download of about 470 MB and another service that can be down.
- **Razor components** instead of Liquid: no extra package, but a layout would be compiled code that a company could never supply itself.

## Consequences
- A change of the layout applies to all invoices at once, also to those already sent. Whoever needs the exact file that was sent has to keep it.
- A new layout is a new file. Letting an Admin upload one is possible later; such a layout is foreign input, so it will need Fluid's limits on steps and output size.
- Making a PDF costs processor time on every request: measured on the development machine, about 30 ms for one line and 0.3 s for the largest invoice (100 lines).
- PeachPDF is before version 1.0. An upgrade is a deliberate change: the tests check the text, the page count and the page numbers, but not the look, so someone has to look at a printed invoice.
- For letters that Noto Sans does not have (Chinese, for example) the library falls back to the fonts of the machine, so they can look different or be missing on another server. Serbian Latin and Cyrillic are covered by a test.
