using System.Diagnostics.CodeAnalysis;

namespace Orvano.Modules.Projects.Domain;

/// <summary>A project's name: 1 to 63 characters after trimming, with no control characters. Unique in its organization, ignoring case.</summary>
internal readonly record struct ProjectName
{
    public const int MaxLength = DisplayName.MaxLength;

    private ProjectName(string value) => Value = value;

    public string Value { get; }

    public static bool TryCreate(string? raw, out ProjectName name, [NotNullWhen(false)] out string? reason) =>
        TryCreate(raw, out name, out _, out reason);

    /// <summary>Checks <paramref name="raw"/>; on failure <paramref name="code"/> is the field code of <see cref="DisplayName"/>.</summary>
    public static bool TryCreate(string? raw, out ProjectName name, [NotNullWhen(false)] out string? code, [NotNullWhen(false)] out string? reason)
    {
        name = default;
        if (!DisplayName.TryCheck(raw, "project", out var trimmed, out code, out reason))
        {
            return false;
        }

        name = new ProjectName(trimmed);
        return true;
    }

    public static ProjectName FromDatabase(string value) => new(value);

    public override string ToString() => Value;
}
