using Microsoft.AspNetCore.RateLimiting;

using CsSsg.Src.Auth;

namespace CsSsg.Src.ApiKeys;

/// <summary>
/// Rejects bulk payloads whose item count exceeds the API key permit's optional batch cap. The cap is read from
/// the endpoint's rate-limit bucket. Non-API-key requests and permits without a cap are unaffected.
/// </summary>
internal sealed class BulkOperationLimitFilter<T> : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!http.IsApiKeyAuthentication
            || http.TryGetApiKeyContext() is not { } apiKey
            || http.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName
            is not { } permitName
            || !apiKey.TryGetPermit(permitName, out var permit)
            || permit.MaxBatchSize is not { } maxBatchSize)
        {
            return await next(context);
        }

        var count = context.Arguments
            .OfType<IEnumerable<T>>()
            .Sum(items => items.Count());
        if (count > maxBatchSize)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Batch too large",
                detail: $"The API key permits at most {maxBatchSize} items for {permitName}.");
        }

        return await next(context);
    }
}

internal static class BulkOperationLimitFilterExtensions
{
    extension(RouteHandlerBuilder route)
    {
        internal RouteHandlerBuilder AddBulkOperationLimitFilter<T>()
            => route.AddEndpointFilter<BulkOperationLimitFilter<T>>();
    }
}
