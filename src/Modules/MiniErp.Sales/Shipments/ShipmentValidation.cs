using MiniErp.Sales.Orders;

namespace MiniErp.Sales.Shipments;

/// <summary>
/// Rules for the lines of a shipment. Errors are keyed by field name (<c>lines[2].quantity</c>) for a 400
/// validation problem. A line of another order, an unknown one and another tenant's give the same error, so
/// nothing is revealed about other tenants (BR-13). Whether that much is still to be shipped is the order's
/// state and answers 409 instead (BR-04).
/// </summary>
internal static class ShipmentValidation
{
    public static Dictionary<string, string[]> Validate(PostShipmentRequest request, SalesOrder order)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.Lines is null || request.Lines.Count == 0)
        {
            errors["lines"] = ["A shipment needs at least one line."];
            return errors;
        }

        if (request.Lines.Count > SalesOrder.MaxLines)
        {
            errors["lines"] = [$"A shipment has at most {SalesOrder.MaxLines} lines, like an order."];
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

            if (SalesOrderLineValidation.QuantityError(line?.Quantity) is { } quantityError)
            {
                errors[$"lines[{i}].quantity"] = [quantityError];
            }
        }

        return errors;
    }
}
