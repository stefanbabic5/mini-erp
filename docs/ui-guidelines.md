# UI guidelines

How the screens of the UI look and behave. The UI is not built yet ([ADR-0032](adr/0032-angular-for-the-ui.md)); these rules hold for every screen from the first one on. It is a tool that employees use all day, so a screen shows much data calmly and does not decorate it.

## Layout

- **A list on the left, the selected document on the right.** Whoever works through the orders goes from one to the next without returning to a list. Orders, posted shipments and posted invoices all use this layout.
- The bar at the top has the company, the screens, the user and the language.
- The document has, from the top: number and customer; status and the most important facts in one line; the actions on the right; tabs (lines, shipments, invoices, customer and terms); the content; the totals in a bar at the bottom that is always visible.
- Only the list and the content scroll. The header of a table stays in place.
- **Under 1100 px of width the list is hidden** and a button opens it over the document. A table that is still too wide scrolls inside its own area, never the whole page.
- The address of the page names the screen and the document, so a link and the Back button work.

## Look

- Font: Tahoma, then Verdana and the sans-serif font of the system; 12.5 px, titles 16 px. Nothing is loaded from another site.
- Lines and spacing separate things, not boxes: no cards, shadows, gradients or rounded corners. An icon only where it says more than a word.
- One colour for what can be done, green. Every other colour carries a meaning.

| Use | Colour |
|---|---|
| Text, secondary text | `#20241f`, `#59635c` |
| Lines between areas, lines between rows | `#aab4ad`, `#e6eae7` |
| Filters and totals (background) | `#eef1ef` |
| Top bar | `#24372f` |
| Main action, focus, selected row | `#1f6b45`; the background of the row `#d6e6dc`; the focus in the top bar is white |
| Error | `#b13a2e` |

## Status

A status is a small coloured block **and its name** in the colour of the text. The colour alone never says anything.

| Order | E-invoice | Colour |
|---|---|---|
| Draft | Waiting for the API key, Withdrawn | grey `#9a9f9b` |
| Released | Pending, Sent | blue `#2d6fb0` |
| Partially shipped | Unanswered | amber `#d08a00` |
| Shipped | Accepted | green `#1f6b45` |
| Invoiced | | black `#20241f` |
| Cancelled | Rejected, Refused, Cancelled | red `#b13a2e` |

## Tables and numbers

- Numbers are aligned to the right, with digits of equal width, and never break into two lines. Texts are aligned to the left.
- Amounts always have two decimals. Quantities have up to three, without zeros at the end. Dates and numbers follow the language: `1.234,50` and `22.12.2026.` in Serbian, `1,234.50` and `22 Dec 2026` in English, as on the printed documents.
- A quantity of zero is a dash (–), so that what is left to do stands out. An amount of zero is `0,00`.
- What is still to be shipped is bold.
- A long name in a list is cut with three dots, and the whole name appears on hover and focus. In the document it wraps and is never cut.

## Actions

- **At most one main action** (filled), the usual next step for the status. The others have only a border.
- An action that the user has no permission for is not shown. One that the status does not allow is shown but disabled, and says why.
- An action that opens a dialog ends with "…".
- **What cannot be undone is said before it is done**, in the dialog: "A posted shipment cannot be changed, only reversed." The button names the work ("Post shipment"), never "OK".
- Shipping and invoicing open a dialog with the lines that have something left, and that quantity already filled in.
- While a request runs, its button is disabled. A repeat after a lost answer uses the same `Idempotency-Key`.

## Loading, empty and errors

- An empty list says why it is empty and what can be done: no orders yet, or none that match the filter.
- Reading the same list or document again keeps the old content until the new one arrives. When another document is selected, the old one disappears at once with its actions, so that nobody releases the wrong order. A text that it is loading appears only when that takes noticeably long.
- An error of a field stands under that field. An error of an action stands above the content, or in its dialog, and stays until the user closes it or tries again. What the user typed stays, also when the session has ended ([ADR-0033](adr/0033-login-on-the-server.md)).
- An error says what happened and what to do, in the language of the user. An unknown one gets a general text with the trace id.

## Keyboard and language

- Everything works without a mouse: the arrows move through the list, Enter opens, Esc closes a dialog, and the focus is always visible and returns to where it was.
- Every text exists in Serbian and in English. No text is put together from pieces, because word order and endings differ.
- Text has a contrast of at least 4.5 : 1 with its background.

## Before a screen is finished

It is looked at in a browser, at 1440 px and at 1024 px, in both languages, with:

- long names of customers and items,
- many rows (an order with 100 lines, a list with several pages),
- an empty list,
- an error from the API, and a lost connection.
