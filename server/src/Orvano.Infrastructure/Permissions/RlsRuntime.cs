using Npgsql;
using Orvano.Infrastructure.Database;

namespace Orvano.Infrastructure.Permissions;

/// <summary>
/// The <c>orvano_rls</c> schema every table policy calls (spec 0030, AC-6): the claim functions and the owner guard.
/// The bootstrap runs <see cref="EnsureAsync"/> on the owner login inside its advisory lock at every start, so the
/// function bodies always follow this code. It has no migration history: nothing else lives in the schema.
/// </summary>
internal static class RlsRuntime
{
    /// <summary>The schema's name.</summary>
    public const string Schema = "orvano_rls";

    // bad_claims() comes first, since claims() names it.
    internal static readonly string[] Statements =
    [
        "CREATE SCHEMA IF NOT EXISTS orvano_rls",
        "REVOKE ALL ON SCHEMA orvano_rls FROM PUBLIC",
        "GRANT USAGE ON SCHEMA orvano_rls TO PUBLIC",
        """
        CREATE OR REPLACE FUNCTION orvano_rls.bad_claims() RETURNS jsonb
        LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp AS $$
        BEGIN
          RAISE EXCEPTION 'orvano.claims is not a JSON object' USING ERRCODE = '22023';
        END
        $$
        """,
        """
        CREATE OR REPLACE FUNCTION orvano_rls.claims() RETURNS jsonb
        LANGUAGE sql STABLE PARALLEL SAFE SET search_path = pg_catalog, pg_temp AS $$
          SELECT CASE WHEN jsonb_typeof(c) = 'object' THEN c ELSE orvano_rls.bad_claims() END
          FROM (SELECT coalesce(nullif(current_setting('orvano.claims', true), ''), '{}')::jsonb AS c) s
        $$
        """,
        """
        CREATE OR REPLACE FUNCTION orvano_rls.uid() RETURNS uuid
        LANGUAGE sql STABLE PARALLEL SAFE SET search_path = pg_catalog, pg_temp AS $$
          SELECT (orvano_rls.claims() ->> 'uid')::uuid
        $$
        """,
        """
        CREATE OR REPLACE FUNCTION orvano_rls.labels() RETURNS text[]
        LANGUAGE sql STABLE PARALLEL SAFE SET search_path = pg_catalog, pg_temp AS $$
          SELECT array(SELECT jsonb_array_elements_text(coalesce(orvano_rls.claims() -> 'labels', '[]'::jsonb)))
        $$
        """,
        """
        CREATE OR REPLACE FUNCTION orvano_rls.guard_owner() RETURNS trigger
        LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$
        BEGIN
          IF NEW.owner_id IS DISTINCT FROM OLD.owner_id AND row_security_active(TG_RELID) THEN
            RAISE EXCEPTION 'owner_id cannot change under permission rules' USING ERRCODE = '42501';
          END IF;
          RETURN NEW;
        END
        $$
        """,
    ];

    /// <summary>
    /// Creates or refreshes the schema and its functions in one transaction on <paramref name="connection"/> (the
    /// owner login). Stops startup when a schema of that name belongs to another role.
    /// </summary>
    public static async Task EnsureAsync(NpgsqlConnection connection, DatabaseLogins logins, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(logins);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var owner = new NpgsqlCommand("SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname = $1", connection, transaction))
        {
            owner.Parameters.Add(new NpgsqlParameter { Value = Schema });
            if (await owner.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string current && current != logins.OwnerUser)
            {
                throw new DatabaseStartupException(
                    $"The schema {Schema} belongs to the role {current}, not to {logins.OwnerUser}. Drop it or give it to {logins.OwnerUser}, then start Orvano again.");
            }
        }

        foreach (var sql in Statements)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
