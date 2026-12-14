using System.Text.RegularExpressions;

namespace Orvano.Modules.Sites.Sites;

/// <summary>
/// The site name rule (spec 0076, AC-2): 1 to 30 lowercase letters, digits and hyphens, a letter or digit at each end and
/// no <c>--</c> (which marks a preview label), unique across the instance, and not one of the reserved names.
/// </summary>
internal static partial class SiteNames
{
    public const string Pattern = "^[a-z0-9](?:[a-z0-9-]{0,28}[a-z0-9])?$";

    /// <summary>Names a site may never take: they read as the instance's own services.</summary>
    public static readonly IReadOnlySet<string> Reserved = new HashSet<string>(StringComparer.Ordinal)
    {
        "admin", "api", "app", "assets", "cdn", "console", "docs", "ftp", "localhost", "mail", "mcp", "orvano", "sites", "smtp", "static", "status", "www",
    };

    /// <summary>Whether <paramref name="name"/> has the shape of a site name (reserved or not).</summary>
    public static bool IsValid(string? name) =>
        name is not null && Rule().IsMatch(name) && !name.Contains("--", StringComparison.Ordinal);

    public static bool IsReserved(string name) => Reserved.Contains(name);

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Rule();
}
