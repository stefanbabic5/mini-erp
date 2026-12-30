using MiniErp.Sales.Orders;

namespace MiniErp.Sales.Shipments;

/// <summary>
/// Field rules of a shipment reversal, keyed by field name (<c>lines[2].quantity</c>) for a 400 validation problem. How
/// much can still come back answers 409 instead (BR-35).
/// </summary>
internal static class ShipmentReversalValidation
{
    public static Dictionary<string, string[]> Validate(PostShipmentReversalRequest request, PostedShipment shipment)
    {
        var errors = new Dictionary<string, string[]>();

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            errors["reason"] = ["Reason is required: it says why the goods are back."];
        }
        else if (reason.Length > PostedShipmentReversal.MaxReasonLength)
        {
            errors["reason"] = [$"Reason must be at most {PostedShipmentReversal.MaxReasonLength} characters."];
        }

        if (request.Lines is null || request.Lines.Count == 0)
        {
            errors["lines"] = ["A reversal needs at least one line."];
            return errors;
        }

        if (request.Lines.Count > shipment.Lines.Count)
        {
            errors["lines"] = ["A reversal has at most as many lines as its shipment."];
            return errors;
        }

        var seen = new HashSet<int>();
        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];

            if (line?.ShipmentLineNo is not { } shipmentLineNo)
            {
                errors[$"lines[{i}].shipmentLineNo"] = ["Shipment line is required."];
            }
            else if (shipment.Lines.All(shipmentLine => shipmentLine.LineNo != shipmentLineNo))
            {
                errors[$"lines[{i}].shipmentLineNo"] = ["The shipment has no such line."];
            }
            else if (!seen.Add(shipmentLineNo))
            {
                errors[$"lines[{i}].shipmentLineNo"] = ["The shipment line is listed more than once."];
            }

            if (SalesOrderLineValidation.QuantityError(line?.Quantity) is { } quantityError)
            {
                errors[$"lines[{i}].quantity"] = [quantityError];
            }
        }

        return errors;
    }
}
