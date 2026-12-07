using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.AccountReset;

/// <summary>
/// <see cref="IAccountEmailLinks"/> (spec 0024, AC-7): an account email's link is current while an invitation still
/// carries its ID, or an unexpired reset row does. Reads on its own connection, never in the caller's transaction.
/// </summary>
internal sealed class AccountEmailLinks(NpgsqlDataSource database, TimeProvider time) : IAccountEmailLinks
{
    private const string Current = """
        SELECT EXISTS (SELECT 1 FROM auth.invitations WHERE email_id = $1)
            OR EXISTS (SELECT 1 FROM auth.account_password_resets WHERE email_id = $1 AND expires_at > $2)
        """;

    public async Task<bool> IsCurrentAsync(EmailId emailId, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(Current);
        command.Parameters.Add(new NpgsqlParameter { Value = emailId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = time.GetUtcNow(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }
}
