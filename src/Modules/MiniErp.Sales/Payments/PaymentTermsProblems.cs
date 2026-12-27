using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MiniErp.Sales.Payments;

internal static class PaymentTermsProblems
{
    /// <summary>For an id in a request body: unknown and another tenant's id give the same error (BR-13).</summary>
    public static ValidationProblem NotFound() =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["paymentTermsId"] = ["Payment terms not found."] });
}
