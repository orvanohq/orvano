using Microsoft.AspNetCore.Builder;
using Orvano.Infrastructure.Api.Contract;

namespace Orvano.Modules.Storage.Transforms;

/// <summary>
/// The contract description of the five transform parameters (spec 0049, AC-2). The handlers read them from the query
/// text themselves (case sensitive, checked before any lookup), so the framework never binds them.
/// </summary>
internal static class TransformParameters
{
    /// <summary>The hard upper bound of <c>Storage:Transforms:MaxOutputDimension</c>.</summary>
    public const int MaxDimensionBound = 16_384;

    public static readonly IReadOnlyList<QueryParameter> All =
    [
        new("w", "Spec 0049: the largest width of a transformed copy, in pixels, up to Storage:Transforms:MaxOutputDimension (4096 by default). Any of w, h, fit, format or q asks for a transformed copy, which never enlarges.",
            Minimum: 1, Maximum: MaxDimensionBound),
        new("h", "The largest height of a transformed copy, like w. With only one of w and h the image fits inside, keeping its shape.",
            Minimum: 1, Maximum: MaxDimensionBound),
        new("fit", "How a transformed copy fills a w by h box: cover (the default, crops the centre), contain (fits inside) or fill (stretches).",
            Values: ["cover", "contain", "fill"]),
        new("format", "The output format: origin (the default: as stored, PNG for a GIF), jpeg, png or webp.",
            Values: ["origin", "jpeg", "png", "webp"]),
        new("q", "The JPEG or WebP quality, 1 to 100 (default 80). Ignored for PNG.", Minimum: 1, Maximum: 100),
    ];

    /// <summary>Lists the five parameters on an operation.</summary>
    public static RouteHandlerBuilder WithTransformParameters(this RouteHandlerBuilder builder) =>
        builder.WithQueryParameters<TransformParams, RouteHandlerBuilder>(All);
}
