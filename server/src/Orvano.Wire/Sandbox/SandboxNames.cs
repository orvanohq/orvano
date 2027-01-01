using System.Text.RegularExpressions;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Sandbox;

/// <summary>
/// The ID rules the executor's control API checks (spec 0053, Data model): a project ID in its canonical lowercase
/// form and a build ID of <c>[a-z0-9_]</c>, so both can appear in Docker names and the socket proxy's path patterns.
/// </summary>
public static partial class SandboxNames
{
    /// <summary>Whether <paramref name="value"/> is a project ID exactly as <see cref="ProjectId"/> prints it.</summary>
    public static bool IsProjectId(string? value) =>
        value is not null
        && ProjectIdText().IsMatch(value)
        && ProjectId.TryParse(value, null, out var parsed)
        && parsed.ToString() == value;

    /// <summary>Whether <paramref name="value"/> is a build ID: 1 to 64 characters of <c>[a-z0-9_]</c>.</summary>
    public static bool IsBuildId(string? value) => value is not null && BuildIdText().IsMatch(value);

    [GeneratedRegex("^prj_[0-9a-hjkmnp-tv-z]{26}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectIdText();

    [GeneratedRegex("^[a-z0-9_]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex BuildIdText();
}
