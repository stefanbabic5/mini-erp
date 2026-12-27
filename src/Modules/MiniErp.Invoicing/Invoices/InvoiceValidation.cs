using MiniErp.Sales.Contracts;

namespace MiniErp.Invoicing.Invoices;

/// <summary>
/// Field rules of an invoice. Errors are keyed by field name (<c>lines[2].quantity</c>) for a 400 validation
/// problem. A line of another order, an unknown one and another tenant's give the same error, so nothing is
/// revealed about other tenants (BR-13). Whether that much was shipped, and when, is the order's state and
/// answers 409 instead (BR-05, BR-19).
/// </summary>
internal static class InvoiceValidation
{
    private const int MaxLines = 100;

    public static Dictionary<string, string[]> Validate(PostInvoiceRequest request, OrderToInvoice order, DateOnly today)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.PostingDate > today)
        {
            errors["postingDate"] = ["An invoice cannot be posted with a date in the future."];
        }

        if (request.Lines is null || request.Lines.Count == 0)
        {
            errors["lines"] = ["An invoice needs at least one line."];
            return errors;
        }

        if (request.Lines.Count > MaxLines)
        {
            errors["lines"] = [$"An invoice has at most {MaxLines} lines, like an order."];
            return errors;
        }

        var seen = new HashSet<Guid>();
        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];

            if (line?.SalesOrderLineId is not { } lineId || lineId == Guid.Empty)
            {
                errors[$"lines[{i}].salesOrderLineId"] = ["Order line is required."];
            }
            else if (order.Lines.All(orderLine => orderLine.Id != lineId))
            {
                errors[$"lines[{i}].salesOrderLineId"] = ["The order has no such line."];
            }
            else if (!seen.Add(lineId))
            {
                errors[$"lines[{i}].salesOrderLineId"] = ["The order line is listed more than once."];
            }

            if (QuantityError(line?.Quantity) is { } quantityError)
            {
                errors[$"lines[{i}].quantity"] = [quantityError];
            }
        }

        return errors;
    }

    // There is no upper limit here: more than was shipped answers 409.
    private static string? QuantityError(decimal? quantity)
    {
        if (quantity is null)
        {
            return "Quantity is required.";
        }

        if (quantity <= 0)
        {
            return "Quantity must be greater than zero.";
        }

        return decimal.Round(quantity.Value, 3) == quantity.Value ? null : "Quantity has at most 3 decimals.";
    }
}
