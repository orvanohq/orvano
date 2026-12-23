using System.Text.RegularExpressions;

namespace Orvano.Executor.Guard;

internal enum GuardNameKind
{
    Run,
    Build,
    Network,
}

/// <summary>A sandbox object's name taken apart, or nothing when it is not one.</summary>
internal sealed partial record GuardName(GuardNameKind Kind, string Instance, string? Project)
{
    /// <summary>A sandbox container's name: <c>orvano-sb-&lt;instance&gt;-r-…</c> or <c>-b-…</c>.</summary>
    public static GuardName? Container(string text) => ContainerText().Match(text) is { Success: true } m
        ? new GuardName(m.Groups["run"].Success ? GuardNameKind.Run : GuardNameKind.Build, m.Groups["instance"].Value, null)
        : null;

    /// <summary>A project network's name: <c>orvano-sb-&lt;instance&gt;-n-prj_…</c>.</summary>
    public static GuardName? Network(string text) => NetworkText().Match(text) is { Success: true } m
        ? new GuardName(GuardNameKind.Network, m.Groups["instance"].Value, m.Groups["project"].Value)
        : null;

    public static bool IsProject(string text) => ProjectText().IsMatch(text);

    [GeneratedRegex("^orvano-sb-(?<instance>[a-z0-9]{1,16})-(?:(?<run>r-[a-f0-9]{12})|b-[a-z0-9_]{1,64})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerText();

    [GeneratedRegex("^orvano-sb-(?<instance>[a-z0-9]{1,16})-n-(?<project>prj_[0-9a-hjkmnp-tv-z]{26})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NetworkText();

    [GeneratedRegex("^prj_[0-9a-hjkmnp-tv-z]{26}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectText();
}
