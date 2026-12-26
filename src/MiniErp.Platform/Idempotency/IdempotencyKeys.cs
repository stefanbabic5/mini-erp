using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace MiniErp.Platform.Idempotency;

/// <summary>Marks an endpoint that accepts an <c>Idempotency-Key</c>, for the OpenAPI document and the tests.</summary>
public sealed class AcceptsIdempotencyKeyMetadata;

/// <summary>
/// The <c>Idempotency-Key</c> header (BR-14, ADR-0015): repeating a request with the same key and body
/// returns the original response and does the work once.
/// </summary>
public static class IdempotencyKeys
{
    public const string HeaderName = "Idempotency-Key";

    /// <summary>
    /// The endpoint answers a repeated request from the stored response. Its handler must do its work in a
    /// <see cref="Database.CrossModuleTransaction"/> and end it with <see cref="IdempotentResponse"/>.
    /// </summary>
    public static RouteHandlerBuilder AcceptsIdempotencyKey(this RouteHandlerBuilder endpoint) =>
        endpoint.WithMetadata(new AcceptsIdempotencyKeyMetadata()).AddEndpointFilter(AnswerAsync);

    /// <summary>
    /// Keeps the body of a request with a key readable after the endpoint has read it, because the filter
    /// hashes it. Runs after authorization, so nothing is buffered for a caller who is refused.
    /// </summary>
    public static IApplicationBuilder UseIdempotencyKeys(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            if (context.Request.Headers.ContainsKey(HeaderName)
                && context.GetEndpoint()?.Metadata.GetMetadata<AcceptsIdempotencyKeyMetadata>() is not null)
            {
                context.Request.EnableBuffering();
            }

            return next(context);
        });

    private static async ValueTask<object?> AnswerAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        if (!request.Headers.TryGetValue(HeaderName, out var header))
        {
            return await next(context);
        }

        // The body could not be read. ASP.NET Core has already answered 400 and will not call the handler.
        if (context.HttpContext.Response.StatusCode >= StatusCodes.Status400BadRequest)
        {
            return await next(context);
        }

        var key = header.ToString();
        if (header.Count != 1 || string.IsNullOrWhiteSpace(key) || key.Length > IdempotencyRecord.MaxKeyLength)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                [HeaderName] = [$"Send one key of 1 to {IdempotencyRecord.MaxKeyLength} characters, for example a UUID."],
            });
        }

        var cancellationToken = context.HttpContext.RequestAborted;
        var responses = context.HttpContext.RequestServices.GetRequiredService<IdempotentResponse>();
        var requestHash = await HashAsync(request, cancellationToken);

        if (await responses.FindAsync(key, cancellationToken) is { } earlier)
        {
            return Repeat(earlier, requestHash, context.HttpContext.Response);
        }

        responses.Begin(key, requestHash, context.HttpContext.Response);
        object? result = null;
        var keyTaken = false;
        try
        {
            result = await next(context);
        }
        catch (IdempotencyKeyTakenException)
        {
            // The handler may have set the ETag of a row that was rolled back.
            context.HttpContext.Response.Headers.Remove(HeaderNames.ETag);
            keyTaken = true;
        }

        if (!keyTaken && IdempotentResponse.IsSuccess(IdempotentResponse.StatusOf(result)))
        {
            return result;
        }

        // The same request may have been committed while this one ran. Then this one was refused only because
        // the work is already done (a newer version, a duplicate SKU), and its answer is the stored one.
        return await responses.FindAsync(key, cancellationToken) is { } concurrent
            ? Repeat(concurrent, requestHash, context.HttpContext.Response)
            : result ?? throw new InvalidOperationException("The idempotency key was taken, but its record cannot be found.");
    }

    private static IResult Repeat(IdempotencyRecord record, string requestHash, HttpResponse response)
    {
        if (record.RequestHash != requestHash)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "The idempotency key was used for another request.",
                detail: "Use a new key for a new request. Only the same request, with the same body, may repeat a key (BR-14).",
                extensions: new Dictionary<string, object?> { ["code"] = "platform.idempotency_key_reused" });
        }

        if (record.ResponseETag is not null)
        {
            response.Headers.ETag = record.ResponseETag;
        }

        if (record.ResponseLocation is not null)
        {
            response.Headers.Location = record.ResponseLocation;
        }

        return record.ResponseBody is null
            ? TypedResults.StatusCode(record.ResponseStatus)
            : TypedResults.Text(record.ResponseBody, "application/json", Encoding.UTF8, record.ResponseStatus);
    }

    // If-Match is left out: a client that lost the answer may have read the new version before it repeats.
    private static async Task<string> HashAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.Body.CanSeek)
        {
            throw new InvalidOperationException($"The request body cannot be read again; {nameof(UseIdempotencyKeys)} is missing from the pipeline.");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method} {request.Path}\n"));

        request.Body.Position = 0;
        var buffer = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
