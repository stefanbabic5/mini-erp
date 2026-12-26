using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using MiniErp.Platform.Idempotency;

namespace MiniErp.Api.Hosting;

/// <summary>Lists the optional <c>Idempotency-Key</c> header and its 422 on every endpoint that accepts it (BR-14).</summary>
internal sealed class IdempotencyKeyHeaderTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.Description.ActionDescriptor.EndpointMetadata.OfType<AcceptsIdempotencyKeyMetadata>().Any())
        {
            operation.Parameters ??= [];
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = IdempotencyKeys.HeaderName,
                In = ParameterLocation.Header,
                Required = false,
                Description = "A new unique value per request, for example a UUID. Repeat a request that got no answer with the same key: the work is done once and the original response is returned.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            });

            operation.Responses ??= [];
            operation.Responses.TryAdd("422", new OpenApiResponse { Description = "The idempotency key was used for another request." });
        }

        return Task.CompletedTask;
    }
}
