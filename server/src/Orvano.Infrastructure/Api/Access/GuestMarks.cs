using Microsoft.AspNetCore.Builder;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// Marks a <c>client</c> endpoint that also serves guests: callers with no credential at all (spec 0030, AC-8). Unlike
/// <c>.AllowAnonymous()</c>, a bearer credential that is sent is still identified and checked (a bad one answers
/// <c>401</c>, never a guest), and the console session cookie is never read. Used with <c>.RequiresProject()</c>: a
/// guest's project comes from <c>Orvano-Project</c> and is left as <see cref="AnonymousProject"/>.
/// </summary>
public sealed class AllowsGuestsMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly AllowsGuestsMetadata Instance = new();

    private AllowsGuestsMetadata()
    {
    }
}

/// <summary>The guest access mark of spec 0030.</summary>
public static class GuestConventions
{
    /// <summary>
    /// The <c>client</c> endpoint also runs for a caller with no credential, as a guest under the project's rules.
    /// Pair it with <c>.RequiresProject()</c> and exactly one scope mark; never with <c>.AllowAnonymous()</c>.
    /// </summary>
    public static TBuilder AllowsGuests<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(AllowsGuestsMetadata.Instance);
    }
}
