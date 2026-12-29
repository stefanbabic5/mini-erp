using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>What came back from SEF. Which one it is decides whether the request may be repeated (BR-27).</summary>
internal abstract record SefAnswer
{
    /// <summary>SEF has the invoice.</summary>
    public sealed record Sent(int HttpStatus, long SalesInvoiceId) : SefAnswer;

    /// <summary>SEF answered in order that it does not take the invoice. Only after the first request does it mean that SEF has no invoice.</summary>
    public sealed record Refused(int HttpStatus, string? Code, string Message) : SefAnswer;

    /// <summary>No proper answer: SEF may or may not have the invoice. The same request is repeated, with the same id.</summary>
    /// <param name="NeverLeft">There was no connection, so SEF certainly did not get this request.</param>
    public sealed record None(int? HttpStatus, string Message, bool NeverLeft = false) : SefAnswer;

    /// <summary>Nothing was sent, because SEF does not answer at the moment (BR-29).</summary>
    public sealed record Paused(TimeSpan RetryAfter) : SefAnswer;
}

/// <summary>
/// The part of the public API of SEF that sends an invoice, with the paths and names of its documentation of 2 July 2026
/// (ADR-0020). It never throws because of what the other side did.
/// </summary>
internal sealed class SefClient(HttpClient http)
{
    public const string ApiKeyHeader = "ApiKey";

    public async Task<SefAnswer> SubmitAsync(string apiKey, Guid requestId, byte[] ubl, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/publicApi/sales-invoice/ubl?requestId={requestId}")
        {
            Content = new ByteArrayContent(ubl) { Headers = { ContentType = new MediaTypeHeaderValue("application/xml") } },
        };
        request.Headers.Add(ApiKeyHeader, apiKey);

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var body = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            return Read((int)response.StatusCode, body);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return new SefAnswer.None(null, exception.Message, IsWithoutConnection(exception));
        }
        catch (OperationCanceledException)
        {
            // Also when the caller cancelled: the request may have arrived, and the caller has to record that.
            return new SefAnswer.None(null, "The connection was cut, or no answer came in time.");
        }
    }

    // Only the errors of setting a connection up. Any other can come after the request was sent, also an unknown one.
    private static bool IsWithoutConnection(Exception exception) => exception is HttpRequestException
    {
        HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError,
    };

    private static SefAnswer Read(int status, string body)
    {
        var json = Parse(body);
        if (status == (int)HttpStatusCode.OK)
        {
            // The answer has three ids; this is the seller's.
            return WholeNumber(json, "SalesInvoiceId") is { } salesInvoiceId
                ? new SefAnswer.Sent(status, salesInvoiceId)
                : new SefAnswer.None(status, "The answer has no SalesInvoiceId.");
        }

        // "Try again later" is not an answer about the invoice.
        var isRefusal = status is >= 400 and < 500 and not (int)HttpStatusCode.RequestTimeout and not (int)HttpStatusCode.TooManyRequests;
        return isRefusal
            ? new SefAnswer.Refused(status, Text(json, "ErrorCode"), Text(json, "Message") ?? $"SEF answered {status}{(status == 401 ? ": the API key is not accepted" : string.Empty)}.")
            : new SefAnswer.None(status, Text(json, "Message") ?? $"SEF answered {status}.");
    }

    /// <summary>The JSON object in the body, or null when there is none.</summary>
    private static JsonElement? Parse(string body)
    {
        try
        {
            var json = JsonElement.Parse(body);
            return json.ValueKind == JsonValueKind.Object ? json : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement? json, string name) =>
        Read(json, name, value => value.ValueKind == JsonValueKind.String ? value.GetString() : null);

    private static long? WholeNumber(JsonElement? json, string name) =>
        Read(json, name, value => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : (long?)null);

    private static T? Read<T>(JsonElement? json, string name, Func<JsonElement, T?> read)
    {
        try
        {
            return json is { } answer && answer.TryGetProperty(name, out var value) ? read(value) : default;
        }
        catch (InvalidOperationException)
        {
            return default; // not valid text, e.g. cut in the middle of a character
        }
    }
}
