using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>What came back from SEF. Which one it is decides whether the request may be repeated (BR-27).</summary>
internal abstract record SefAnswer
{
    /// <summary>SEF has the invoice.</summary>
    public sealed record Sent(int HttpStatus, long SalesInvoiceId) : SefAnswer;

    /// <summary>SEF has cancelled the invoice.</summary>
    public sealed record Cancelled(int HttpStatus) : SefAnswer;

    /// <summary>SEF answered in order that it does not take the invoice. Only after the first request does it mean that SEF has no invoice.</summary>
    public sealed record Refused(int HttpStatus, string? Code, string Message) : SefAnswer;

    /// <summary>No proper answer: SEF may or may not have the invoice. The same request is repeated, with the same id.</summary>
    /// <param name="NeverLeft">There was no connection, so SEF certainly did not get this request.</param>
    public sealed record None(int? HttpStatus, string Message, bool NeverLeft = false) : SefAnswer;

    /// <summary>The status of one invoice, by its name at SEF.</summary>
    public sealed record Status(string Value, string? Comment) : SefAnswer;

    /// <summary>What changed on one day, in the order of SEF.</summary>
    public sealed record Changes(IReadOnlyList<SefStatusChange> List) : SefAnswer;

    /// <summary>Nothing was sent, because SEF does not answer at the moment (BR-29).</summary>
    public sealed record Paused(TimeSpan RetryAfter) : SefAnswer;
}

/// <param name="Status">The new status, by its name at SEF.</param>
internal sealed record SefStatusChange(long SalesInvoiceId, string Status, string? Comment);

/// <summary>
/// The part of the public API of SEF that sends an invoice or a credit note, cancels an invoice and reads its status, with the paths and names of its documentation of 2 July 2026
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
        return await SendAsync(apiKey, request, ReadSubmitted, cancellationToken);
    }

    /// <summary>
    /// Cancels an invoice that SEF has (<c>storno</c>). The request has no id, so SEF does not recognise a repeated one and
    /// refuses it: whether the first one worked, only the status of the invoice tells.
    /// </summary>
    public async Task<SefAnswer> CancelAsync(string apiKey, long salesInvoiceId, string creditMemoNo, string reason, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/publicApi/sales-invoice/storno")
        {
            Content = JsonContent.Create(new { invoiceId = salesInvoiceId, stornoNumber = creditMemoNo, stornoComment = reason }),
        };
        return await SendAsync(apiKey, request, ReadCancelled, cancellationToken);
    }

    /// <summary>The names of SEF for an invoice that does not count any more.</summary>
    public static bool IsCancelled(string sefStatus) => sefStatus is "Storno" or "Cancelled";

    public async Task<SefAnswer> ReadStatusAsync(string apiKey, long salesInvoiceId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/publicApi/sales-invoice?invoiceId={salesInvoiceId}");
        return await SendAsync(apiKey, request, ReadStatus, cancellationToken);
    }

    /// <param name="day">A day that is over: SEF does not list today's changes.</param>
    public async Task<SefAnswer> ReadChangesAsync(string apiKey, DateOnly day, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/publicApi/sales-invoice/changes?date={day:yyyy-MM-dd}");
        return await SendAsync(apiKey, request, ReadChanges, cancellationToken);
    }

    /// <param name="readOk">Reads the body of an answer with status 200; null when it does not say what it should.</param>
    private async Task<SefAnswer> SendAsync(string apiKey, HttpRequestMessage request, Func<JsonElement?, SefAnswer?> readOk, CancellationToken cancellationToken)
    {
        request.Headers.Add(ApiKeyHeader, apiKey);

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var body = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            return Read((int)response.StatusCode, body, readOk);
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

    private static SefAnswer.Sent? ReadSubmitted(JsonElement? json) =>
        // The answer has three ids; this is the seller's.
        WholeNumber(json, "SalesInvoiceId") is { } salesInvoiceId ? new SefAnswer.Sent((int)HttpStatusCode.OK, salesInvoiceId) : null;

    private static SefAnswer.Cancelled? ReadCancelled(JsonElement? json) =>
        Text(json, "Status") is { } status && IsCancelled(status) ? new SefAnswer.Cancelled((int)HttpStatusCode.OK) : null;

    private static SefAnswer.Status? ReadStatus(JsonElement? json) =>
        Text(json, "Status") is { } status ? new SefAnswer.Status(status, Text(json, "Comment")) : null;

    // One change that cannot be read makes the whole day unread: skipping it could lose a decision without a trace.
    private static SefAnswer.Changes? ReadChanges(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Array } list)
        {
            return null;
        }

        var changes = new List<SefStatusChange>();
        foreach (var change in list.EnumerateArray())
        {
            if (WholeNumber(change, "SalesInvoiceId") is not { } salesInvoiceId || Text(change, "NewInvoiceStatus") is not { } status)
            {
                return null;
            }

            changes.Add(new SefStatusChange(salesInvoiceId, status, Text(change, "Comment")));
        }

        return new SefAnswer.Changes(changes);
    }

    private static SefAnswer Read(int status, string body, Func<JsonElement?, SefAnswer?> readOk)
    {
        var json = Parse(body);
        if (status == (int)HttpStatusCode.OK)
        {
            return readOk(json) ?? new SefAnswer.None(status, "The answer cannot be read.");
        }

        // "Try again later" is not an answer about the invoice.
        var isRefusal = status is >= 400 and < 500 and not (int)HttpStatusCode.RequestTimeout and not (int)HttpStatusCode.TooManyRequests;
        return isRefusal
            ? new SefAnswer.Refused(status, Text(json, "ErrorCode"), Text(json, "Message") ?? $"SEF answered {status}{(status == 401 ? ": the API key is not accepted" : string.Empty)}.")
            : new SefAnswer.None(status, Text(json, "Message") ?? $"SEF answered {status}.");
    }

    /// <summary>The JSON in the body, or null when it is none.</summary>
    private static JsonElement? Parse(string body)
    {
        try
        {
            return JsonElement.Parse(body);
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
            return json is { ValueKind: JsonValueKind.Object } answer && answer.TryGetProperty(name, out var value) ? read(value) : default;
        }
        catch (InvalidOperationException)
        {
            return default; // not valid text, e.g. cut in the middle of a character
        }
    }
}
