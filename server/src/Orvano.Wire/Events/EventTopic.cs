using System.Text.RegularExpressions;

namespace Orvano.Wire.Events;

/// <summary>
/// The topic of an event (spec 0008, "Topic name"): the type with the resource put in its middle, such as
/// <c>db.posts.created</c> for the type <c>db.row.created</c> and the resource <c>posts</c>.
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
            throw new ArgumentException("A resource is 1 to 63 lowercase letters, digits, underscores or hyphens.", nameof(resource));
        }

        var parts = type.Split('.');
        if (parts.Length != 3)
        {
            throw new ArgumentException($"The type '{type}' has two parts, so it takes no resource.", nameof(type));
        }

        return $"{parts[0]}.{resource}.{parts[2]}";
    }

    /// <summary>Whether a resource name matches <c>^[a-z0-9_-]{1,63}$</c>.</summary>
    public static bool IsValidResource(string? resource) => resource is not null && ResourceGrammar().IsMatch(resource);

    [GeneratedRegex("^[a-z0-9_-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ResourceGrammar();
}
