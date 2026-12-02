using System.Diagnostics.CodeAnalysis;

namespace Orvano.Modules.Projects.Domain;

/// <summary>
/// The rule project and platform names share (spec 0012, "Name rules"): 1 to 63 characters after trimming, with no
/// control characters. Field codes: only white space gives <c>too_short</c>, over 63 characters <c>too_long</c>, a
/// control character <c>invalid_format</c>.
/// </summary>
internal static class DisplayName
{
    public const int MaxLength = 63;

    public static bool TryCheck(string? raw, string noun, out string trimmed, [NotNullWhen(false)] out string? code, [NotNullWhen(false)] out string? reason)
    {
        trimmed = raw?.Trim() ?? "";
        var length = trimmed.EnumerateRunes().Count();
        (code, reason) = length == 0 ? ("too_short", $"A {noun} name cannot be empty.")
            : length > MaxLength ? ("too_long", $"A {noun} name is at most {MaxLength} characters.")
            : trimmed.Any(char.IsControl) ? ("invalid_format", $"A {noun} name cannot hold control characters.")
            : ((string?)null, (string?)null);
        return code is null;
    }
}
