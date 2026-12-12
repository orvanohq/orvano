using System.Globalization;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>The client name rule of spec 0063, AC-4: 1 to 200 characters after trimming, with no control, format or line breaking character.</summary>
internal static class ClientNames
{
    public const int MaxLength = 200;

    /// <summary>The name a registration stores when none is given or it fails the rule.</summary>
    public const string Unnamed = "Unnamed MCP client";

    /// <summary>The agent name the consent page suggests when the client's name fails the agent token name rule.</summary>
    public const string SuggestedFallback = "MCP client";

    /// <summary>The trimmed name, or <see langword="null"/> when it fails the rule.</summary>
    public static string? Clean(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxLength)
        {
            return null;
        }

        foreach (var c in trimmed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return null;
            }
        }

        return trimmed;
    }
}
