using System.Text.RegularExpressions;
using Orvano.Wire.Events;

namespace Orvano.Infrastructure.Events;

/// <summary>
/// One event pattern of a webhook or an event trigger (spec 0057, AC-8; spec 0064, AC-5): <c>*</c>, or 2, 3 or 4 dot separated
/// parts (4 from spec 0094, AC-16, for the row topics <c>db.&lt;database&gt;.&lt;table&gt;.&lt;action&gt;</c>), each <c>*</c> or
/// <c>[a-z0-9_-]{1,63}</c>. It matches an event whose type or topic has as many parts and equals it part by part, a
/// <c>*</c> part matching exactly one part.
/// </summary>
public sealed partial class EventPattern
{
    private readonly string[] _parts;

    private EventPattern(string text)
    {
        Text = text;
        _parts = text == "*" ? [] : text.Split('.');
    }

    /// <summary>The pattern as sent.</summary>
    public string Text { get; }

    /// <summary>Whether the pattern is the lone <c>*</c>.</summary>
    public bool IsAll => _parts.Length == 0;

    /// <summary>Parses one pattern's grammar, or answers null.</summary>
    public static EventPattern? Parse(string? text)
    {
        if (text is null || text.Length > 255)
        {
            return null;
        }

        if (text == "*")
        {
            return new EventPattern(text);
        }

        var parts = text.Split('.');
        return parts.Length is >= 2 and <= 4 && parts.All(p => p == "*" || Part().IsMatch(p)) ? new EventPattern(text) : null;
    }

    /// <summary>Whether an event of <paramref name="type"/> about <paramref name="resource"/> matches.</summary>
    public bool Matches(string type, string? resource)
    {
        if (IsAll)
        {
            return true;
        }

        return Equal(type.Split('.')) || (resource is not null && Equal(EventTopic.Of(type, resource).Split('.')));
    }

    /// <summary>
    /// Whether some deliverable type could match: by its type, or by its topic with any names in the resource slots,
    /// so <c>db.shop.posts.*</c> is valid before a database named <c>shop</c> or a table named <c>posts</c> exists.
    /// </summary>
    public bool CanMatchSomething()
    {
        if (IsAll)
        {
            return true;
        }

        foreach (var definition in DeliverableEvents.All)
        {
            var type = definition.Type.Split('.');
            if (Equal(type))
            {
                return true;
            }

            if (definition.Resource is not null && type.Length == 3 && _parts.Length == 2 + definition.ResourceParts
                && PartMatches(_parts[0], type[0]) && PartMatches(_parts[^1], type[2]))
            {
                return true;
            }
        }

        return false;
    }

    private bool Equal(string[] parts)
    {
        if (parts.Length != _parts.Length)
        {
            return false;
        }

        for (var i = 0; i < parts.Length; i++)
        {
            if (!PartMatches(_parts[i], parts[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool PartMatches(string pattern, string part) => pattern == "*" || string.Equals(pattern, part, StringComparison.Ordinal);

    [GeneratedRegex("^[a-z0-9_-]{1,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Part();
}

/// <summary>The patterns of one webhook or event trigger, checked together (spec 0057, AC-8; spec 0064, AC-5).</summary>
public sealed class EventPatternSet
{
    private readonly EventPattern[] _patterns;

    private EventPatternSet(EventPattern[] patterns) => _patterns = patterns;

    /// <summary>The patterns as sent, in order.</summary>
    public IReadOnlyList<string> Texts => [.. _patterns.Select(p => p.Text)];

    /// <summary>
    /// Parses and checks the list of at most <paramref name="max"/> patterns, or answers the problem's detail naming the first
    /// bad pattern; <paramref name="holder"/> names what holds them (<c>webhook</c>, <c>trigger</c>).
    /// </summary>
    public static EventPatternSet? Parse(IReadOnlyList<string?>? texts, int max, string holder, out string? problem)
    {
        problem = null;
        if (texts is null || texts.Count == 0)
        {
            problem = $"Give 1 to {max} event patterns, such as db.default.posts.* or user.created.";
            return null;
        }

        if (texts.Count > max)
        {
            problem = $"A {holder} holds at most {max} event patterns; this list has {texts.Count}.";
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var patterns = new List<EventPattern>(texts.Count);
        foreach (var text in texts)
        {
            var pattern = EventPattern.Parse(text);
            if (pattern is null)
            {
                problem = $"'{Shorten(text)}' is not an event pattern. Use *, or 2 to 4 parts of lowercase letters, digits, _ and - or *, joined by dots.";
                return null;
            }

            if (!seen.Add(pattern.Text))
            {
                problem = $"The pattern '{pattern.Text}' is listed twice.";
                return null;
            }

            if (!pattern.CanMatchSomething())
            {
                problem = $"The pattern '{pattern.Text}' matches no event a {holder} receives. List the types with GET /v1/webhooks/event_types.";
                return null;
            }

            patterns.Add(pattern);
        }

        return new EventPatternSet([.. patterns]);
    }

    /// <summary>The stored patterns of an endpoint, trusted: they passed <see cref="Parse"/> when saved.</summary>
    public static EventPatternSet FromStored(IReadOnlyList<string> texts) =>
        new([.. texts.Select(t => EventPattern.Parse(t)).OfType<EventPattern>()]);

    /// <summary>Whether any pattern matches an event of <paramref name="type"/> about <paramref name="resource"/>.</summary>
    public bool Matches(string type, string? resource) => _patterns.Any(p => p.Matches(type, resource));

    private static string Shorten(string? text) => text is null ? "null" : text.Length <= 80 ? text : text[..80] + "...";
}
