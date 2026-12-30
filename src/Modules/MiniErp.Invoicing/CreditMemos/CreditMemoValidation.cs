using MiniErp.Invoicing.Invoices;

namespace MiniErp.Invoicing.CreditMemos;

/// <summary>
/// Field rules of a credit memo, keyed by field name (<c>lines[2].quantity</c>) for a 400 validation problem. How much is
/// left of the invoice, and what the state of its e-invoice allows, answers 409 instead (BR-31, BR-32).
/// </summary>
internal static class CreditMemoValidation
{
    public static Dictionary<string, string[]> Validate(PostCreditMemoRequest request, PostedInvoice invoice, DateOnly today)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.PostingDate > today)
        {
            errors["postingDate"] = ["A credit memo cannot be posted with a date in the future."];
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            errors["reason"] = ["Reason is required: it says why the invoice is corrected."];
        }
        else if (reason.Length > PostedCreditMemo.MaxReasonLength)
        {
            errors["reason"] = [$"Reason must be at most {PostedCreditMemo.MaxReasonLength} characters."];
        }

        if (request.Lines is null || request.Lines.Count == 0)
        {
            errors["lines"] = ["A credit memo needs at least one line."];
            return errors;
        }

        if (request.Lines.Count > invoice.Lines.Count)
        {
            errors["lines"] = ["A credit memo has at most as many lines as its invoice."];
            return errors;
        }

        var seen = new HashSet<int>();
        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];

            if (line?.InvoiceLineNo is not { } invoiceLineNo)
            {
                errors[$"lines[{i}].invoiceLineNo"] = ["Invoice line is required."];
            }
            else if (invoice.Lines.All(invoiceLine => invoiceLine.LineNo != invoiceLineNo))
            {
                errors[$"lines[{i}].invoiceLineNo"] = ["The invoice has no such line."];
            }
            else if (!seen.Add(invoiceLineNo))
            {
                errors[$"lines[{i}].invoiceLineNo"] = ["The invoice line is listed more than once."];
            }

            if (line?.Quantity is null == line?.PriceReduction is null)
            {
                errors[$"lines[{i}]"] = ["A line has either a quantity or a price reduction."];
            }
            else if (line!.Quantity is { } quantity && Error("Quantity", quantity, decimals: 3) is { } quantityError)
            {
                errors[$"lines[{i}].quantity"] = [quantityError];
            }
            else if (line.PriceReduction is { } reduction && Error("Price reduction", reduction, decimals: 2) is { } reductionError)
            {
                errors[$"lines[{i}].priceReduction"] = [reductionError];
            }
        }

        return errors;
    }

    private static string? Error(string name, decimal value, int decimals)
    {
        if (value <= 0)
        {
            return $"{name} must be greater than zero.";
        }

        return decimal.Round(value, decimals) == value ? null : $"{name} has at most {decimals} decimals.";
    }
}
