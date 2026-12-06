using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.SigningKeys;

/// <summary>A project's current signing key as a signer needs it: its ID and its protected private half.</summary>
/// <param name="Id">The key; its text is the token's <c>kid</c>.</param>
/// <param name="ProtectedPrivateKey">The <c>ISecretProtector</c> output of the PKCS #8 private key.</param>
internal sealed record CurrentSigningKey(SigningKeyId Id, byte[] ProtectedPrivateKey);

/// <summary>A key made in memory: its ID, its public JWK, and its protected private half (empty in a dry run).</summary>
internal sealed record NewSigningKey(SigningKeyId Id, string PublicJwk, byte[] ProtectedPrivateKey, DateTimeOffset CreatedAt);

/// <summary>
/// The one place that reads, makes and locks a project's signing keys (spec 0016). Every change to a project's keys
/// (rotate, revoke, the "ensure a current key" step) takes the transaction advisory lock
/// <c>orvano.signing_key:&lt;project id&gt;</c> after the project hold; a signer reads the current key <c>FOR SHARE</c>,
/// so a <c>revoke_previous</c> waits for signers in flight. Callers open the transaction, set the project wall and hold
/// the project first.
/// </summary>
internal sealed partial class SigningKeyStore(
    ISecretProtector protector,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IDryRunContext dryRun,
    AuthMetrics metrics,
    ILogger<SigningKeyStore> logger)
{
    private const string Lock = "SELECT pg_advisory_xact_lock(hashtextextended('orvano.signing_key:' || $1, 0))";

    private const string CurrentForShare = "SELECT id, private_key FROM auth.signing_keys WHERE project_id = $1 AND retires_at IS NULL FOR SHARE";

    private const string Insert = """
        INSERT INTO auth.signing_keys (id, project_id, algorithm, public_jwk, private_key, created_at)
        VALUES ($1, $2, $3, $4, $5, $6)
        """;

    /// <summary>Takes the project's signing key advisory lock for the rest of the transaction.</summary>
    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Lock, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = projectId.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The project's current key, read <c>FOR SHARE</c>. With none, takes the advisory lock, reads again, and makes one
    /// (protect, insert, <c>signing_key.created</c> and its audit row with the tenant context's actor). In a dry run with
    /// no current key it makes nothing and answers <see langword="null"/>: a dry run never makes a key or a data key.
    /// </summary>
    public async Task<CurrentSigningKey?> EnsureCurrentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, OrganizationId organizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await ReadCurrentAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false) is { } found)
        {
            return found;
        }

        if (dryRun.Active)
        {
            return null;
        }

        await LockAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await ReadCurrentAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false) is { } madeMeanwhile)
        {
            return madeMeanwhile;
        }

        var key = await MakeAsync(projectId, now, cancellationToken).ConfigureAwait(false);
        await InsertAsync(connection, transaction, projectId, organizationId, key, cancellationToken).ConfigureAwait(false);
        return new CurrentSigningKey(key.Id, key.ProtectedPrivateKey);
    }

    /// <summary>
    /// Makes an ES256 key in memory. Outside a dry run the private half is protected under the project's data key, with the
    /// key's ID as context (which may make the data key, spec 0009); in a dry run it is thrown away unprotected.
    /// </summary>
    public async Task<NewSigningKey> MakeAsync(ProjectId projectId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var id = SigningKeyId.New();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var jwk = CreateSigningKeyJob.PublicJwk(key.ExportParameters(includePrivateParameters: false), id);
        if (dryRun.Active)
        {
            return new NewSigningKey(id, jwk, [], now);
        }

        var pkcs8 = key.ExportPkcs8PrivateKey();
        try
        {
            var protectedKey = await protector.ProtectAsync(SecretScope.ForProject(projectId), SigningKeyJobs.Purpose,
                new SecretValue(Convert.ToBase64String(pkcs8)), id.ToString(), cancellationToken).ConfigureAwait(false);
            return new NewSigningKey(id, jwk, protectedKey, now);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    /// <summary>Inserts a key as the current one and writes <c>signing_key.created</c> with its audit row. In a dry run it writes nothing.</summary>
    public async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, OrganizationId organizationId, NewSigningKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (dryRun.Active)
        {
            return;
        }

        await using (var insert = new NpgsqlCommand(Insert, connection, transaction))
        {
            insert.Parameters.Add(SigningKeyJobs.Uuid(key.Id.Value));
            insert.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
            insert.Parameters.Add(new NpgsqlParameter { Value = SigningKey.Es256, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = key.PublicJwk, NpgsqlDbType = NpgsqlDbType.Jsonb });
            insert.Parameters.Add(new NpgsqlParameter { Value = key.ProtectedPrivateKey, NpgsqlDbType = NpgsqlDbType.Bytea });
            insert.Parameters.Add(new NpgsqlParameter { Value = key.CreatedAt.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, transaction, SigningKeyCreated.Definition, organizationId, projectId, null,
            new SigningKeyCreated(key.Id, projectId, SigningKey.Es256), key.CreatedAt, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(SigningKeyCreated.Type, "signing_key", key.Id.ToString(),
            SigningKeyJobs.Diff("after", SigningKey.Es256, key.Id), organizationId, projectId, key.CreatedAt), cancellationToken).ConfigureAwait(false);
        metrics.SigningKeyCreated();
        LogCreated(logger, key.Id, projectId);
    }

    private static async Task<CurrentSigningKey?> ReadCurrentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CurrentForShare, connection, transaction);
        command.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new CurrentSigningKey(SigningKeyId.From(reader.GetGuid(0)), (byte[])reader.GetValue(1))
            : null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the signing key {SigningKeyId} for the project {ProjectId}")]
    private static partial void LogCreated(ILogger logger, SigningKeyId signingKeyId, ProjectId projectId);
}
