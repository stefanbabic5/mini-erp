using MiniErp.Invoicing.Printing;

namespace MiniErp.Invoicing.CreditMemos.Pdf;

/// <summary>
/// What the layout of a credit memo can print (CreditMemoLayout.html). Amounts and dates are already text, so a layout
/// decides only where something stands, never how it is calculated or rounded.
/// </summary>
internal sealed record CreditMemoPdfModel(
    CreditMemoPdfLabels Labels,
    string Logo, // the picture itself as a data: address, because the PDF loads nothing from outside; empty when there is none
    string No,
    string IssueDate,
    string PlaceOfIssue,
    string InvoiceNo,
    string InvoiceDate,
    string Reason,
    CreditMemoPdfParty Seller,
    CreditMemoPdfParty Customer,
    IReadOnlyList<CreditMemoPdfLine> Lines,
    IReadOnlyList<CreditMemoPdfVatAmount> VatAmounts,
    IReadOnlyList<CreditMemoPdfVatExemption> VatExemptions,
    string NetAmount,
    string VatAmount,
    string GrossAmount)
{
    /// <summary>The credit memo must be read together with its lines and the VAT amounts.</summary>
    public static CreditMemoPdfModel From(PostedCreditMemo memo, byte[]? logo, CreditMemoPdfLabels labels) => new(
        labels,
        logo is null ? string.Empty : $"data:image/png;base64,{Convert.ToBase64String(logo)}",
        memo.No,
        PrintedText.Date(memo.PostingDate, labels.DateFormat),
        memo.SellerCity,
        memo.InvoiceNo,
        PrintedText.Date(memo.InvoicePostingDate, labels.DateFormat),
        memo.Reason,
        new CreditMemoPdfParty(memo.SellerName, memo.SellerAddress, $"{memo.SellerPostalCode} {memo.SellerCity}".Trim(), memo.SellerTaxId, memo.SellerRegistrationNo),
        // An old invoice can lack parts of its customer (BR-22), and the credit memo says what the invoice says.
        new CreditMemoPdfParty(memo.CustomerName, memo.CustomerAddress, $"{memo.CustomerPostalCode} {memo.CustomerCity}".Trim(), memo.CustomerTaxId, memo.CustomerRegistrationNo),
        memo.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new CreditMemoPdfLine(
                line.LineNo,
                line.Sku,
                line.Kind == CreditKind.Price ? $"{line.ItemName} ({labels.PriceReduction})" : line.ItemName,
                $"{PrintedText.Quantity(line.Quantity, labels.Numbers)} {line.UnitOfMeasureCode}".Trim(),
                PrintedText.Amount(line.UnitPrice, labels.Numbers),
                PrintedText.Percent(line.VatPercent, labels.Numbers),
                PrintedText.Amount(line.NetAmount, labels.Numbers)))
            .ToList(),
        memo.VatAmounts
            .OrderByDescending(rate => rate.VatPercent)
            .Select(rate => new CreditMemoPdfVatAmount(
                PrintedText.Percent(rate.VatPercent, labels.Numbers), PrintedText.Amount(rate.NetAmount, labels.Numbers), PrintedText.Amount(rate.VatAmount, labels.Numbers)))
            .ToList(),
        // One reason is printed once, with the numbers of all its lines.
        memo.Lines
            .Where(line => line.VatExemptionCode is not null)
            .GroupBy(line => (Code: line.VatExemptionCode!, Text: labels.VatExemptionText(line)!))
            .OrderBy(lines => lines.Min(line => line.LineNo))
            .Select(lines => new CreditMemoPdfVatExemption(lines.Key.Code, lines.Key.Text, string.Join(", ", lines.Select(line => line.LineNo).Order())))
            .ToList(),
        PrintedText.Amount(memo.NetAmount, labels.Numbers),
        PrintedText.Amount(memo.VatAmount, labels.Numbers),
        PrintedText.Amount(memo.GrossAmount, labels.Numbers));
}

internal sealed record CreditMemoPdfParty(string Name, string Address, string City, string TaxId, string RegistrationNo);

/// <param name="Quantity">With its unit, e.g. "3 kom".</param>
/// <param name="UnitPrice">What is credited for one unit.</param>
internal sealed record CreditMemoPdfLine(int LineNo, string Sku, string ItemName, string Quantity, string UnitPrice, string VatPercent, string NetAmount);

internal sealed record CreditMemoPdfVatAmount(string VatPercent, string NetAmount, string VatAmount);

/// <param name="Lines">Numbers of the lines with this reason, e.g. "1, 3".</param>
internal sealed record CreditMemoPdfVatExemption(string Code, string Text, string Lines);
