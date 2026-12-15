using Npgsql;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Setup;

/// <summary>Reads the claim from <c>auth.instance</c> (implements <see cref="IInstanceClaim"/>).</summary>
internal sealed class InstanceClaimReader(NpgsqlDataSource database) : IInstanceClaim
{
    public async Task<InstanceClaimInfo?> GetAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT account_id, organization_name, claimed_at FROM auth.instance WHERE id = 1");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new InstanceClaimInfo(reader.IsDBNull(0) ? null : AccountId.From(reader.GetGuid(0)), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2))
            : null;
    }
}
