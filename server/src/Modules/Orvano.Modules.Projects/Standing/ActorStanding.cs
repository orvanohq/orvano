using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Standing;

/// <summary>
/// Answers <see cref="IActorStanding"/> (spec 0056, AC-11) with one read of the key or of the membership, on the app
/// login behind the project wall. Expiry is not read: a key that merely expired keeps what it scheduled. A function
/// actor (spec 0062) is answered by the Functions module through <see cref="IFunctionStanding"/>.
/// </summary>
internal sealed class ActorStanding(NpgsqlDataSource database, IFunctionStanding functions) : IActorStanding
{
    private const string Wall = "SELECT set_config('orvano.project_id', $1, true)";

    private const string KeySql = """
        SELECT scopes FROM projects.api_keys WHERE id = $1 AND project_id = $2 AND revoked_at IS NULL
        """;

    private const string MemberSql = """
        SELECT m.role FROM projects.members m JOIN projects.projects p ON p.organization_id = m.organization_id
         WHERE p.id = $1 AND m.account_id = $2
        """;

    private static readonly string[] Roles = ["viewer", "developer", "admin"];

    public async Task<bool> StillMayAsync(ProjectId project, ActorType type, Guid id, string scope, string minimumRole, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        var minimum = Array.IndexOf(Roles, minimumRole);
        if (minimum < 0)
        {
            throw new ArgumentException($"'{minimumRole}' is not a role.", nameof(minimumRole));
        }

        if (type == ActorType.Function)
        {
            // Spec 0062, AC-7: a function stands while it exists; its key held every scope.
            return await functions.ExistsAsync(project, FunctionId.From(id), cancellationToken).ConfigureAwait(false);
        }

        if (type is not (ActorType.ApiKey or ActorType.Account))
        {
            return false;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var wall = new NpgsqlCommand(Wall, connection, transaction))
        {
            wall.Parameters.Add(new NpgsqlParameter { Value = project.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
            await wall.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        bool answer;
        if (type == ActorType.ApiKey)
        {
            await using var command = new NpgsqlCommand(KeySql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter { Value = project.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            var scopes = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string[];
            // Scopes are compared exactly, as the scope marks compare them.
            answer = scopes is not null && scopes.Contains(scope, StringComparer.Ordinal);
        }
        else
        {
            await using var command = new NpgsqlCommand(MemberSql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = project.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
            var role = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            answer = role is not null && Array.IndexOf(Roles, role) >= minimum;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return answer;
    }
}
