using Microsoft.AspNetCore.Http;
using Orvano.Wire.Api;

namespace Orvano.Infrastructure.Api.DryRun;

/// <summary>What one request's <c>Orvano-Dry-Run</c> header says (spec 0006).</summary>
public enum DryRunHeaderValue
{
    /// <summary>No header.</summary>
    Absent,

    /// <summary>One value, <c>true</c> in any case.</summary>
    True,

    /// <summary>One value, <c>false</c> in any case.</summary>
    False,

    /// <summary>Any other value, or the header sent more than once.</summary>
    Invalid,
}

/// <summary>
/// The one parser of <c>Orvano-Dry-Run</c> (spec 0006), shared by the dry run stage and the agent dry run only check
/// (spec 0033, AC-14), so both always agree on what a dry run is.
/// </summary>
public static class DryRunHeader
{
    /// <summary>Reads the header: exactly one value, <c>true</c> or <c>false</c> in any case, else <see cref="DryRunHeaderValue.Invalid"/>.</summary>
    public static DryRunHeaderValue Read(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Headers.TryGetValue(ApiHeaders.DryRun, out var values))
        {
            return DryRunHeaderValue.Absent;
        }

        var value = values.Count == 1 ? values[0] : null;
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ? DryRunHeaderValue.True
            : string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ? DryRunHeaderValue.False
            : DryRunHeaderValue.Invalid;
    }

    /// <summary>Whether the request asks for a dry run: one value, <c>true</c> in any case.</summary>
    public static bool IsSet(HttpRequest request) => Read(request) == DryRunHeaderValue.True;
}
