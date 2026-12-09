namespace Orvano.Modules.Ai.Mcp;

/// <summary>The origin rule of <c>/mcp</c> (spec 0035, AC-3).</summary>
internal static class McpOrigins
{
    /// <summary>
    /// The origin in one form (<c>https://host:port</c>, lowercase, no default port), or <see langword="null"/> when the
    /// text is not an http or https origin with no path, query, user or wildcard. The value <c>null</c> is not an origin.
    /// </summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains('*', StringComparison.Ordinal)
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.AbsolutePath != "/" || text != text.Trim()
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo)
            || text.TrimEnd('/').Count(c => c == '/') != 2)
        {
            return null;
        }

        return uri.IsDefaultPort ? $"{uri.Scheme}://{uri.IdnHost}" : $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}";
    }
}
