using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Orvano.Modules.Projects.Platforms;

/// <summary>
/// The identifier rule of each platform type (spec 0012, "Platform identifiers"). The stored value is always the
/// normal form <see cref="TryCreate"/> returns.
/// </summary>
internal static partial class PlatformIdentifier
{
    public const int MaxBundleIdLength = 155;
    public const int MaxPackageNameLength = 255;

    /// <summary>The rule of each type, said in one sentence, for the <c>detail</c> of a refused identifier.</summary>
    public static string RuleOf(PlatformType type) => type switch
    {
        PlatformType.Web => "A web identifier is an origin: http:// or https://, a host and an optional port, such as https://app.example.com or http://localhost:5173.",
        PlatformType.Ios => $"An iOS identifier is a bundle id of 1 to {MaxBundleIdLength} characters: letters, digits and hyphens in two or more parts joined by dots, such as com.example.app.",
        PlatformType.Android => $"An Android identifier is a package name of 1 to {MaxPackageNameLength} characters: two or more parts joined by dots, each starting with a letter and holding letters, digits and underscores, such as com.example.app.",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown platform type."),
    };

    /// <summary>Checks <paramref name="raw"/> against the rule of <paramref name="type"/> and answers its normal form.</summary>
    public static bool TryCreate(PlatformType type, string? raw, [NotNullWhen(true)] out string? identifier, [NotNullWhen(false)] out string? reason)
    {
        identifier = null;
        switch (type)
        {
            case PlatformType.Web:
                if (!WebOrigin.TryParse(raw, out var origin, out var why))
                {
                    reason = why + " " + RuleOf(type);
                    return false;
                }

                identifier = origin.Text;
                reason = null;
                return true;

            case PlatformType.Ios:
                return Check(raw, MaxBundleIdLength, BundleId(), type, out identifier, out reason);

            case PlatformType.Android:
                return Check(raw, MaxPackageNameLength, PackageName(), type, out identifier, out reason);

            default:
                throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown platform type.");
        }
    }

    private static bool Check(string? raw, int maxLength, Regex rule, PlatformType type, [NotNullWhen(true)] out string? identifier, [NotNullWhen(false)] out string? reason)
    {
        var trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0 || trimmed.Length > maxLength || !rule.IsMatch(trimmed))
        {
            identifier = null;
            reason = RuleOf(type);
            return false;
        }

        identifier = trimmed;
        reason = null;
        return true;
    }

    [GeneratedRegex(@"^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex BundleId();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackageName();
}
