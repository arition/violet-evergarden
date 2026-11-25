using System.Globalization;
using System.Threading.RateLimiting;

namespace Violet.Api;

/// <summary>Returns consistent throttling responses from setup and sign-in.</summary>
internal static class OwnerAuthResponses
{
    /// <summary>Uses the limiter's retry estimate when available.</summary>
    internal static IResult TooManyRequests(HttpContext context, RateLimitLease lease) => TooManyRequests(context,
        lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? retryAfter : TimeSpan.FromSeconds(1));

    /// <summary>Sends a positive Retry-After delay without revealing request details.</summary>
    internal static IResult TooManyRequests(HttpContext context, TimeSpan retryAfter)
    {
        context.Response.Headers.RetryAfter = Math.Max(1, Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }
}
