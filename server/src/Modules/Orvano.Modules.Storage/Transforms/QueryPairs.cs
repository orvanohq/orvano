using Microsoft.AspNetCore.Http;

namespace Orvano.Modules.Storage.Transforms;

/// <summary>
/// The query string as sent, in order, with case sensitive keys (spec 0049, AC-2). <see cref="HttpRequest.Query"/>
/// merges keys that differ only in case, so <c>W</c> would count as <c>w</c>; the transform rules need the spelling.
/// </summary>
internal static class QueryPairs
{
    /// <summary>The decoded key and value pairs of <paramref name="request"/>'s query (a <c>+</c> is a space).</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Of(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Parse(request.QueryString.Value);
    }

    /// <summary>Parses a query string with or without its leading <c>?</c>; empty segments are skipped.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Parse(string? query)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrEmpty(query))
        {
            return pairs;
        }

        foreach (var segment in query.TrimStart('?').Split('&'))
        {
            if (segment.Length == 0)
            {
                continue;
            }

            var equals = segment.IndexOf('=', StringComparison.Ordinal);
            var key = equals < 0 ? segment : segment[..equals];
            var value = equals < 0 ? "" : segment[(equals + 1)..];
            pairs.Add(new(Decode(key), Decode(value)));
        }

        return pairs;
    }

    private static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
}
