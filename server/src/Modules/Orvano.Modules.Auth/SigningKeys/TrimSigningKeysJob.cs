using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.UserSessions.Tokens;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.SigningKeys;

/// <summary>
/// <c>auth.signing_keys.trim</c> (spec 0016, AC-16), hourly: deletes the keys whose <c>retires_at</c> has passed, one
/// transaction per project (held first), writing <c>signing_key.deleted</c> and its audit row per key.
/// </summary>
internal sealed partial class TrimSigningKeysJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    PublicKeyCache publicKeys,
    SigningKeySigner signer,
    TimeProvider time,
    ILogger<TrimSigningKeysJob> logger) : IJobHandler<NoPayload>
{
    private const string Delete = "DELETE FROM auth.signing_keys WHERE project_id = $1 AND retires_at <= $2 RETURNING id, algorithm";

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var trimmed = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var removed = new List<(SigningKeyId Id, string Algorithm)>();
            await using (var delete = new NpgsqlCommand(Delete, connection, transaction))
            {
                delete.Parameters.Add(SigningKeyJobs.Uuid(project.Id.Value));
                delete.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
                await using var reader = await delete.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    removed.Add((SigningKeyId.From(reader.GetGuid(0)), reader.GetString(1)));
                }
            }

            foreach (var (id, algorithm) in removed)
            {
                await outbox.WriteAsync(connection, transaction, SigningKeyDeleted.Definition, project.OrganizationId, project.Id, null,
                    new SigningKeyDeleted(id, project.Id), now, cancellationToken).ConfigureAwait(false);
                await audit.WriteAsync(connection, transaction, new AuditEntry(SigningKeyDeleted.Type, "signing_key", id.ToString(),
                    SigningKeyJobs.Diff("before", algorithm, id), project.OrganizationId, project.Id, now), cancellationToken).ConfigureAwait(false);
            }

            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            if (removed.Count > 0)
            {
                publicKeys.Forget(project.Id);
                signer.Forget(project.Id);
                trimmed += removed.Count;
            }
        }

        if (trimmed > 0)
        {
            LogTrimmed(logger, trimmed);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} retired signing keys")]
    private static partial void LogTrimmed(ILogger logger, int count);
}
