using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Domain;

/// <summary>A project: one app's backend. Its schema and roles are made by the provisioner in the same transaction.</summary>
internal sealed class Project
{
    private Project(ProjectId id, OrganizationId organizationId, ProjectName name, DateTimeOffset createdAt)
    {
        Id = id;
        OrganizationId = organizationId;
        Name = name;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public ProjectId Id { get; private set; }

    public OrganizationId OrganizationId { get; private set; }

    public ProjectName Name { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Project Create(OrganizationId organizationId, ProjectName name, DateTimeOffset now) =>
        new(ProjectId.New(), organizationId, name, now);

    /// <summary>A project read back from its row.</summary>
    public static Project FromDatabase(ProjectId id, OrganizationId organizationId, ProjectName name, DateTimeOffset createdAt, DateTimeOffset updatedAt) =>
        new(id, organizationId, name, createdAt) { UpdatedAt = updatedAt };

    /// <summary>
    /// Renames the project (spec 0012). Answers whether anything changed: the same name, compared exactly, writes
    /// nothing, and a name that differs only by case is a change.
    /// </summary>
    public bool Rename(ProjectName name, DateTimeOffset now)
    {
        if (string.Equals(Name.Value, name.Value, StringComparison.Ordinal))
        {
            return false;
        }

        Name = name;
        UpdatedAt = now;
        return true;
    }
}
