using System.Data.Common;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Modules.Projects.Cors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Projects;

/// <summary>
/// Reads <c>projects.projects</c> for other modules on the app login (implements <see cref="IProjectDirectory"/>), and
/// answers the web origin check (spec 0018) and the app scheme check (spec 0025) from <see cref="WebOriginSnapshot"/>.
/// </summary>
internal sealed class ProjectDirectory(NpgsqlDataSource database, WebOriginSnapshot origins) : IProjectDirectory
{
    public bool IsRegisteredWebOrigin(ProjectId projectId, string origin) => origins.IsAllowed(projectId, origin);

    public bool IsRegisteredAppScheme(ProjectId projectId, string scheme) => origins.IsAppScheme(projectId, scheme);

    private const string Find = "SELECT id, organization_id, name, created_at FROM projects.projects WHERE id = $1";
    private const string List = "SELECT id, organization_id, name, created_at FROM projects.projects ORDER BY id";
    private const string Hold = "SELECT 1 FROM projects.projects WHERE id = $1 FOR KEY SHARE";

    public async Task<ProjectSummary?> FindAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(Find);
        command.Parameters.Add(Uuid(projectId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken cancellationToken)
    {
        var projects = new List<ProjectSummary>();
        await using var command = database.CreateCommand(List);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            projects.Add(Read(reader));
        }

        return projects;
    }

    public async Task<bool> HoldAsync(DbConnection connection, DbTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var command = new NpgsqlCommand(Hold, (NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
        command.Parameters.Add(Uuid(projectId.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static ProjectSummary Read(NpgsqlDataReader reader) =>
        new(ProjectId.From(reader.GetGuid(0)), OrganizationId.From(reader.GetGuid(1)), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3));

    private static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };
}
