using System.Diagnostics.CodeAnalysis;

namespace Orvano.Modules.Projects.Domain;

/// <summary>A project's name: 1 to 63 characters after trimming, with no control characters. Unique in its organization, ignoring case.</summary>
internal readonly record struct ProjectName
{
    public const int MaxLength = 63;

    private ProjectName(string value) => Value = value;

    public string Value { get; }

    public static bool TryCreate(string? raw, out ProjectName name, [NotNullWhen(false)] out string? reason)
    {
        name = default;
        var trimmed = raw?.Trim() ?? "";
        var length = trimmed.EnumerateRunes().Count();

        reason = length == 0 ? "A project name cannot be empty."
            : length > MaxLength ? $"A project name is at most {MaxLength} characters."
            : trimmed.Any(char.IsControl) ? "A project name cannot hold control characters."
            : null;

        if (reason is null)
        {
            name = new ProjectName(trimmed);
            return true;
        }

        return false;
    }

    public static ProjectName FromDatabase(string value) => new(value);

    public override string ToString() => Value;
}
