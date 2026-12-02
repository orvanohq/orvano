using Npgsql;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Members;

/// <summary>Reads the one organization from <c>projects.organizations</c> (implements <see cref="IOrganizationDirectory"/>).</summary>
internal sealed class OrganizationDirectory(NpgsqlDataSource database) : IOrganizationDirectory
{
    public async Task<OrganizationSummary?> GetAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT id, name, slug FROM projects.organizations ORDER BY created_at, id LIMIT 1");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new OrganizationSummary(OrganizationId.From(reader.GetGuid(0)), reader.GetString(1), reader.GetString(2))
            : null;
    }
}
