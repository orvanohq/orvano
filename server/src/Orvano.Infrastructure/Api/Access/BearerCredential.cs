using Microsoft.AspNetCore.Http;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// Reads a bearer token for one credential kind (spec 0033, shared by every bearer stage in <c>Identify</c>): exactly one
/// <c>Authorization</c> value of the form <c>Bearer &lt;token&gt;</c> (the scheme in any case, one space), whose token
/// starts with the kind's prefix and holds no space. Anything else belongs to other stages.
/// </summary>
public static class BearerCredential
{
    private const string Bearer = "Bearer ";

    /// <summary>The token, or <see langword="null"/> when the request carries no such bearer token.</summary>
    public static string? Read(HttpRequest request, string prefix)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        if (request.Headers.Authorization is not { Count: 1 } values || values[0] is not { } value)
        {
            return null;
        }

        if (value.Length <= Bearer.Length || !value.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = value[Bearer.Length..];
        return token.StartsWith(prefix, StringComparison.Ordinal) && !token.Contains(' ', StringComparison.Ordinal) ? token : null;
    }
}
