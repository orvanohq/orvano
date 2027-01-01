using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Domain;

/// <summary>An organization: owns projects and members. Version 1 has exactly one, made at first run (feature 12).</summary>
internal sealed partial class Organization
{
    private Organization(OrganizationId id, string name, string slug, DateTimeOffset createdAt)
    {
        Id = id;
        Name = name;
        Slug = slug;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public OrganizationId Id { get; private set; }

    /// <summary>1 to 63 characters after trimming.</summary>
    public string Name { get; private set; }

    /// <summary>Unique, 3 to 40 lowercase letters, digits and hyphens, starting and ending with a letter or digit.</summary>
    public string Slug { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static bool TryCreate(string? name, string? slug, DateTimeOffset now, [NotNullWhen(true)] out Organization? organization, [NotNullWhen(false)] out string? reason)
    {
        organization = null;
        var trimmed = name?.Trim() ?? "";
        var length = trimmed.EnumerateRunes().Count();

        reason = length is 0 or > 63 ? "An organization name is 1 to 63 characters."
            : slug is null || !SlugPattern().IsMatch(slug) ? "A slug is 3 to 40 lowercase letters, digits and hyphens, starting and ending with a letter or digit."
            : null;

        if (reason is not null)
        {
            return false;
        }

        organization = new Organization(OrganizationId.New(), trimmed, slug!, now);
        return true;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,38}[a-z0-9]\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();
}
