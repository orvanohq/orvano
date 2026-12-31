using Microsoft.AspNetCore.Builder;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>Where a route answers when the console has an address of its own (spec 0105).</summary>
public enum HostPlacement
{
    /// <summary>The API host and the console host: a route outside <c>/v1</c> the console needs.</summary>
    Both,

    /// <summary>The console host only: the endpoints that start a console session in a browser.</summary>
    Console,

    /// <summary>The API host only: a <c>management</c> endpoint the console never calls.</summary>
    Api,
}

/// <summary>A route's explicit place. Without it a <c>management</c> endpoint answers on both hosts and any other route on the API host only.</summary>
/// <param name="Placement">Where it answers.</param>
public sealed record HostPlacementMetadata(HostPlacement Placement);

/// <summary>The host marks of spec 0105. They mean nothing while no console address is set.</summary>
public static class HostMarks
{
    /// <summary>
    /// The route, outside <c>/v1</c>, also answers on the console host. The console host refuses every route without a mark
    /// that is no <c>management</c> endpoint, so add this only to one the console cannot work without (<c>HostMarkTests</c>
    /// holds the list).
    /// </summary>
    public static TBuilder ServedOnConsoleHost<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => Place(builder, HostPlacement.Both);

    /// <summary>The endpoint answers on the console host only: it starts a console session in a browser.</summary>
    public static TBuilder OnlyOnConsoleHost<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => Place(builder, HostPlacement.Console);

    /// <summary>The <c>management</c> endpoint answers on the API host only.</summary>
    public static TBuilder OnlyOnApiHost<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => Place(builder, HostPlacement.Api);

    private static TBuilder Place<TBuilder>(TBuilder builder, HostPlacement placement)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new HostPlacementMetadata(placement));
    }
}
