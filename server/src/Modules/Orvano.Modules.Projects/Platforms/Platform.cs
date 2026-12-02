using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Platforms;

/// <summary>
/// A client app allowed to call a project (spec 0012): a web origin, an iOS bundle id or an Android package name. It
/// belongs to exactly one project, its type never changes, and its identifier is always in normal form.
/// </summary>
internal sealed class Platform
{
    private Platform(PlatformId id, ProjectId projectId, PlatformType type, string name, string identifier, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        Id = id;
        ProjectId = projectId;
        Type = type;
        Name = name;
        Identifier = identifier;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
    }

    public PlatformId Id { get; private set; }

    public ProjectId ProjectId { get; private set; }

    public PlatformType Type { get; private set; }

    public string Name { get; private set; }

    public string Identifier { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A new platform. The caller checked the name and the identifier (<see cref="PlatformIdentifier"/>).</summary>
    public static Platform Create(ProjectId projectId, PlatformType type, string name, string identifier, DateTimeOffset now) =>
        new(PlatformId.New(), projectId, type, name, identifier, now, now);

    /// <summary>
    /// Changes the name, the identifier or both (each already checked, <see langword="null"/> to keep it). Answers the
    /// fields that changed, compared exactly; none means nothing to write.
    /// </summary>
    public IReadOnlyList<string> Change(string? name, string? identifier, DateTimeOffset now)
    {
        var changed = new List<string>();
        if (name is not null && !string.Equals(name, Name, StringComparison.Ordinal))
        {
            Name = name;
            changed.Add("name");
        }

        if (identifier is not null && !string.Equals(identifier, Identifier, StringComparison.Ordinal))
        {
            Identifier = identifier;
            changed.Add("identifier");
        }

        if (changed.Count > 0)
        {
            UpdatedAt = now;
        }

        return changed;
    }
}
