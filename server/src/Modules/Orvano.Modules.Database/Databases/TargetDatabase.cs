using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Databases;

/// <summary>
/// One database of a project, resolved from its name (spec 0094, AC-11): every per database request, migration and row
/// event carries it. The name only picks the ID; every schema and role name is built from <see cref="Project"/> and
/// <see cref="Id"/>.
/// </summary>
/// <param name="Project">The project.</param>
/// <param name="Id">The database's ID, the project's own value for <c>default</c>.</param>
/// <param name="Name">The database's name.</param>
internal sealed record TargetDatabase(ProjectId Project, DatabaseId Id, string Name)
{
    /// <summary>The project's built in database.</summary>
    public static TargetDatabase DefaultOf(ProjectId project) => new(project, DatabaseId.DefaultOf(project), DatabaseNames.Default);

    /// <summary>Whether this is the project's built in database.</summary>
    public bool IsDefault => Id.IsDefaultOf(Project);
}
