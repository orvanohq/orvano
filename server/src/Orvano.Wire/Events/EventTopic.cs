using System.Text.RegularExpressions;

namespace Orvano.Wire.Events;

/// <summary>
/// The topic of an event (spec 0008, "Topic name"): the type with the resource put in its middle, such as
/// <c>storage.photos.created</c> for the type <c>storage.file.created</c> and the resource <c>photos</c>, or
/// <c>db.shop.posts.created</c> for the type <c>db.row.created</c> and the two part resource <c>shop.posts</c> (spec 0094).
/// </summary>
public static partial class EventTopic
{
    /// <summary>
    /// With no resource, the type itself. With a resource, the type must have three parts, and the result is the first
    /// part, the resource and the third part joined by dots. Throws <see cref="ArgumentException"/> on a bad type or
    /// resource.
    /// </summary>
    public static string Of(string type, string? resource)
    {
        if (!EventDefinition.IsValidType(type))
        {
            throw new ArgumentException("Use 2 or 3 lowercase snake_case parts joined by dots, such as project.created.", nameof(type));
        }

        if (resource is null)
        {
            return type;
        }

        if (!IsValidResource(resource))
        {
            throw new ArgumentException("A resource is one or two names joined by a dot, each 1 to 63 lowercase letters, digits, underscores or hyphens.", nameof(resource));
        }

        var parts = type.Split('.');
        if (parts.Length != 3)
        {
            throw new ArgumentException($"The type '{type}' has two parts, so it takes no resource.", nameof(type));
        }

        return $"{parts[0]}.{resource}.{parts[2]}";
    }

    /// <summary>Whether a resource matches <c>^[a-z0-9_-]{1,63}(\.[a-z0-9_-]{1,63})?$</c>: one name or two.</summary>
    public static bool IsValidResource(string? resource) => resource is not null && ResourceGrammar().IsMatch(resource);

    /// <summary>Whether a resource is valid and has exactly <paramref name="parts"/> dot separated names.</summary>
    public static bool IsValidResource(string? resource, int parts) =>
        IsValidResource(resource) && resource!.Count(c => c == '.') + 1 == parts;

    [GeneratedRegex("^[a-z0-9_-]{1,63}(\\.[a-z0-9_-]{1,63})?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ResourceGrammar();
}
