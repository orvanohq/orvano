using Microsoft.AspNetCore.Builder;

namespace Orvano.Infrastructure.Api.RateLimiting;

/// <summary>Marks an endpoint that counts in the <c>files</c> rate limit tier (spec 0043, AC-15).</summary>
public sealed class FileRateLimitMetadata
{
    internal static readonly FileRateLimitMetadata Instance = new();

    private FileRateLimitMetadata()
    {
    }
}

/// <summary>The <c>.UsesFileRateLimit()</c> mark.</summary>
public static class FileRateLimitMarks
{
    /// <summary>
    /// Counts the endpoint per client address in the partition <c>files:&lt;address&gt;</c> at <c>Api:RateLimits:FileUrls</c>
    /// (spec 0043), apart from the anonymous API budget: a page of images behind one address must not spend it.
    /// Only for an anonymous endpoint that serves file links.
    /// </summary>
    public static TBuilder UsesFileRateLimit<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(FileRateLimitMetadata.Instance);
}
