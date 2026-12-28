using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace MiniErp.EInvoiceSimulator;

/// <summary>
/// The part of the public API of SEF that a sender needs, with the paths, parameters and names of its
/// documentation of 2 July 2026. What the documentation does not say is decided in ADR-0020.
/// </summary>
internal static class SefEndpoints
{
    public const string PathPrefix = "/api/publicApi";

    private const int MaxKeyLength = 100;

    // In SEF the invoice has one id for the seller and another for the buyer. The difference shows a sender
    // that keeps the wrong one.
    private const long PurchaseIdOffset = 1_000_000;

    public static void MapSefEndpoints(this IEndpointRouteBuilder app)
    {
        var sef = app.MapGroup(PathPrefix).WithTags("SEF").AddEndpointFilter(RequireApiKeyAsync);
        sef.MapPost("/sales-invoice/ubl", SubmitAsync).Accepts<string>("application/xml");
        sef.MapGet("/sales-invoice", GetAsync);
    }

    // Every key is accepted and stands for one sender, so a key needs no registration.
    private static async ValueTask<object?> RequireApiKeyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var apiKey = context.HttpContext.Request.Headers["ApiKey"].ToString();
        return string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > MaxKeyLength
            ? TypedResults.Unauthorized()
            : await next(context);
    }

    private static async Task<Results<Ok<SubmittedInvoice>, BadRequest<SefError>, UnauthorizedHttpResult>> SubmitAsync(
        HttpRequest request,
        [FromHeader(Name = "ApiKey")] string? apiKey,
        string? requestId,
        InvoiceStore invoices,
        CurrentSettings settings,
        Random random,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > MaxKeyLength || requestId.Any(char.IsControl))
        {
            return Refused(new Refusal("SimulatorInvalidRequestId", $"requestId is mandatory, with at most {MaxKeyLength} characters."));
        }

        var (invoice, refusal) = await UblInvoice.ReadAsync(request.Body, cancellationToken);
        if (invoice is null)
        {
            return Refused(refusal!);
        }

        var now = clock.GetUtcNow();
        var decision = random.NextDouble() < settings.Value.RejectionRate ? InvoiceStatus.Rejected : InvoiceStatus.Approved;
        var (id, notAdded) = await invoices.AddAsync(
            new NewInvoice(apiKey!, requestId, invoice, now, decision, now.AddSeconds(settings.Value.DecisionDelaySeconds)),
            cancellationToken);

        return id is { } salesInvoiceId
            ? TypedResults.Ok(new SubmittedInvoice(salesInvoiceId + PurchaseIdOffset, salesInvoiceId + PurchaseIdOffset, salesInvoiceId))
            : Refused(notAdded!);
    }

    private static async Task<Results<Ok<SalesInvoice>, NotFound, UnauthorizedHttpResult>> GetAsync(
        [FromHeader(Name = "ApiKey")] string? apiKey,
        long invoiceId,
        InvoiceStore invoices,
        CancellationToken cancellationToken) =>
        await invoices.FindAsync(apiKey!, invoiceId, cancellationToken) is { } invoice
            ? TypedResults.Ok(new SalesInvoice(invoice.Status, invoice.SalesInvoiceId, invoice.StatusChangedAt))
            : TypedResults.NotFound();

    private static BadRequest<SefError> Refused(Refusal refusal) => TypedResults.BadRequest(new SefError(refusal.Message, refusal.Code));

    // SEF writes names with a capital letter, ASP.NET Core with a small one unless told otherwise.
    private sealed record SubmittedInvoice(
        [property: JsonPropertyName("InvoiceId")] long InvoiceId,
        [property: JsonPropertyName("PurchaseInvoiceId")] long PurchaseInvoiceId,
        [property: JsonPropertyName("SalesInvoiceId")] long SalesInvoiceId);

    private sealed record SalesInvoice(
        [property: JsonPropertyName("Status")] InvoiceStatus Status,
        [property: JsonPropertyName("InvoiceId")] long InvoiceId,
        [property: JsonPropertyName("LastModifiedUtc")] DateTimeOffset LastModifiedUtc);

    private sealed record SefError(
        [property: JsonPropertyName("Message")] string Message,
        [property: JsonPropertyName("ErrorCode")] string ErrorCode);
}
