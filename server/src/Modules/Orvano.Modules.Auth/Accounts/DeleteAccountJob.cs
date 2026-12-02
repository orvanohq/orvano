using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Auth.SignIn;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Accounts;

/// <summary>The payload of <c>auth.delete_account</c>: the removed member's account.</summary>
/// <param name="AccountId">The account to delete.</param>
internal sealed record DeleteAccountPayload(AccountId AccountId);

/// <summary>The JSON metadata of the Auth module's own job payloads with fields.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DeleteAccountPayload))]
internal sealed partial class AuthPayloadJsonContext : JsonSerializerContext;

/// <summary>The <c>auth.delete_account</c> job kind (spec 0011, "Delete the account").</summary>
internal static class AccountJobs
{
    public static readonly JobDefinition<DeleteAccountPayload> DeleteAccount =
        new("auth.delete_account", AuthPayloadJsonContext.Default.DeleteAccountPayload, new JobOptions());

    public static Task<JobId?> EnqueueAsync(IJobQueue queue, NpgsqlConnection connection, NpgsqlTransaction transaction, AccountId accountId, CancellationToken cancellationToken) =>
        queue.EnqueueAsync(connection, transaction, DeleteAccount, new DeleteAccountPayload(accountId),
            new EnqueueOptions { DedupeKey = $"account-delete:{accountId}" }, cancellationToken);
}

/// <summary>
/// <c>auth.delete_account</c>, in one transaction on the app login: when the account is gone already, nothing.
/// Otherwise it revokes every invitation the account made (<c>inviter_removed</c>), deletes the account (its sessions
/// cascade, and the claim and inviter links become <see langword="null"/>) and its throttle row, and writes
/// <c>account.deleted</c> with its audit row, actor <c>system</c>. Safe to run twice.
/// </summary>
internal sealed partial class DeleteAccountJob(
    NpgsqlDataSource database,
    IOrganizationDirectory organizations,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<DeleteAccountJob> logger) : IJobHandler<DeleteAccountPayload>
{
    private const string FindAccount = "SELECT email, name FROM auth.accounts WHERE id = $1 FOR UPDATE";
    private const string CountSessions = "SELECT count(*)::int FROM auth.account_sessions WHERE account_id = $1";
    private const string Delete = "DELETE FROM auth.accounts WHERE id = $1";
    private const string DeleteThrottle = "DELETE FROM auth.sign_in_failures WHERE email_key = $1";

    public async Task HandleAsync(JobContext<DeleteAccountPayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var accountId = job.Payload.AccountId;
        var organizationId = (await organizations.GetAsync(cancellationToken).ConfigureAwait(false))?.Id;
        var now = time.GetUtcNow();

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // The inviter lock comes before the account row lock: invite creation takes it first too, then needs a key share
        // lock on this row for its foreign key, so the other order could deadlock.
        await using (var lockInviter = new NpgsqlCommand(Invitations.InvitationRevoker.InviterLock, connection, transaction))
        {
            lockInviter.Parameters.Add(new NpgsqlParameter { Value = accountId.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
            await lockInviter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        string email;
        string name;
        await using (var find = new NpgsqlCommand(FindAccount, connection, transaction))
        {
            find.Parameters.Add(Uuid(accountId.Value));
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            email = reader.GetString(0);
            name = reader.GetString(1);
        }

        await Invitations.InvitationRevoker.RevokeByInviterAsync(connection, transaction, outbox, audit, accountId, Invitations.RevokeReasons.InviterRemoved, organizationId, now, cancellationToken).ConfigureAwait(false);

        int sessions;
        await using (var count = new NpgsqlCommand(CountSessions, connection, transaction))
        {
            count.Parameters.Add(Uuid(accountId.Value));
            sessions = (int)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        await using (var delete = new NpgsqlCommand(Delete, connection, transaction))
        {
            delete.Parameters.Add(Uuid(accountId.Value));
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var throttle = new NpgsqlCommand(DeleteThrottle, connection, transaction))
        {
            throttle.Parameters.Add(new NpgsqlParameter { Value = SignInThrottle.KeyFor(email), NpgsqlDbType = NpgsqlDbType.Text });
            await throttle.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, transaction, AccountDeleted.Definition, organizationId, null, null, new AccountDeleted(accountId, sessions), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(AccountDeleted.Type, "account", accountId.ToString(), Before(email, name), organizationId, null, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        metrics.SessionsEnded("removed", sessions);
        LogDeleted(logger, accountId);
    }

    private static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static JsonElement Before(string email, string name)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("before");
            writer.WriteString("email", email);
            writer.WriteString("name", name);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted the account {AccountId} of a removed member")]
    private static partial void LogDeleted(ILogger logger, AccountId accountId);
}
