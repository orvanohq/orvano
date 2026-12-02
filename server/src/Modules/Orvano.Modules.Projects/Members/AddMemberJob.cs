using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Members;

/// <summary>The payload of <c>projects.add_member</c>: only the account. The role is read from Auth, never carried.</summary>
/// <param name="AccountId">The account waiting to become a member.</param>
internal sealed record AddMemberPayload(AccountId AccountId);

/// <summary>The JSON metadata of the Projects module's own job payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(AddMemberPayload))]
internal sealed partial class ProjectsJsonContext : JsonSerializerContext;

/// <summary>The <c>projects.add_member</c> job kind (spec 0011, "Add the member").</summary>
internal static class MemberJobs
{
    public static readonly JobDefinition<AddMemberPayload> AddMember =
        new("projects.add_member", ProjectsJsonContext.Default.AddMemberPayload, new JobOptions());

    /// <summary>One queued or running job per account.</summary>
    public static string DedupeKey(AccountId accountId) => $"member:{accountId}";

    public static Task<JobId?> EnqueueAsync(IJobQueue queue, NpgsqlConnection connection, NpgsqlTransaction transaction, AccountId accountId, CancellationToken cancellationToken) =>
        queue.EnqueueAsync(connection, transaction, AddMember, new AddMemberPayload(accountId), new EnqueueOptions { DedupeKey = DedupeKey(accountId) }, cancellationToken);
}

/// <summary>
/// <c>projects_members</c>: turns each <c>invitation.accepted</c> into a <c>projects.add_member</c> job, and on
/// <c>account.deleted</c> removes any member row the account still has (the backstop of spec 0011: no member row ever
/// outlives its account). The removal takes the organization row lock first, like every other change that can take
/// someone off <c>admin</c>. It skips the last admin rule on purpose (the account is gone, so its row grants nobody
/// anything), and logs an <c>Error</c> when it leaves the organization with no admin. Database work only, safe to repeat.
/// </summary>
internal sealed partial class ProjectsMembersConsumer(IJobQueue queue, IOutboxWriter outbox, IAuditWriter audit, TimeProvider time, ILogger<ProjectsMembersConsumer> logger) : IEventConsumer
{
    private const string LockOrganizations = "SELECT id FROM projects.organizations FOR UPDATE";
    private const string CountAdmins = "SELECT count(*)::int FROM projects.members WHERE role = 'admin'";

    private const string FindByAccount = "SELECT id, organization_id, role, created_at, updated_at FROM projects.members WHERE account_id = $1 FOR UPDATE";

    public string Name => "projects_members";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [InvitationAccepted.Definition, AccountDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type == InvitationAccepted.Type)
            {
                var accepted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.InvitationAccepted)
                    ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no invitation.accepted payload.");
                await MemberJobs.EnqueueAsync(queue, context.Connection, context.Transaction, accepted.AccountId, cancellationToken).ConfigureAwait(false);
            }
            else if (recorded.Event.Type == AccountDeleted.Type)
            {
                var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.AccountDeleted)
                    ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no account.deleted payload.");
                await RemoveLeftoversAsync(deleted.AccountId, context, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RemoveLeftoversAsync(AccountId accountId, EventConsumerContext context, CancellationToken cancellationToken)
    {
        await using (var lockOrganizations = new NpgsqlCommand(LockOrganizations, context.Connection, context.Transaction))
        {
            await lockOrganizations.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var leftovers = new List<Member>();
        await using (var find = new NpgsqlCommand(FindByAccount, context.Connection, context.Transaction))
        {
            find.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                leftovers.Add(Member.FromDatabase(MemberId.From(reader.GetGuid(0)), OrganizationId.From(reader.GetGuid(1)), accountId,
                    MemberRoles.FromName(reader.GetString(2)), reader.GetFieldValue<DateTimeOffset>(3), reader.GetFieldValue<DateTimeOffset>(4)));
            }
        }

        if (leftovers.Count == 0)
        {
            return;
        }

        var now = time.GetUtcNow();
        foreach (var member in leftovers)
        {
            await ManageMembersEndpoints.WriteRemovalAsync(context.Connection, context.Transaction, outbox, audit, member, now, cancellationToken).ConfigureAwait(false);
        }

        if (leftovers.Any(m => m.Role == MemberRole.Admin))
        {
            await using var count = new NpgsqlCommand(CountAdmins, context.Connection, context.Transaction);
            if ((int)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! == 0)
            {
                LogNoAdminLeft(logger, accountId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Removing the member row of the deleted account {AccountId} left the organization with no admin. Make someone an admin again with SQL on projects.members")]
    private static partial void LogNoAdminLeft(ILogger logger, AccountId accountId);
}

/// <summary>
/// <c>projects.add_member</c> (spec 0011, "Add the member"), in one transaction on the app login: when the account is
/// gone or holds no <c>pending_role</c> (removed, or added already) or is a member already, nothing. Otherwise the member
/// with the pending role, <c>member.added</c> and its audit row, actor <c>system</c>. The role always comes from Auth's
/// <c>pending_role</c>, so a replayed event or a retried dead job never adds someone who was removed.
/// </summary>
internal sealed partial class AddMemberJob(
    NpgsqlDataSource database,
    IAccountDirectory accounts,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    TimeProvider time,
    ILogger<AddMemberJob> logger) : IJobHandler<AddMemberPayload>
{
    private const string FindMember = "SELECT 1 FROM projects.members WHERE account_id = $1";
    private const string FindOrganization = "SELECT id FROM projects.organizations ORDER BY created_at, id LIMIT 1 FOR SHARE";

    private const string InsertMember = """
        INSERT INTO projects.members (id, organization_id, account_id, role, created_at, updated_at) VALUES ($1, $2, $3, $4, $5, $5)
        ON CONFLICT (organization_id, account_id) DO NOTHING
        """;

    public async Task HandleAsync(JobContext<AddMemberPayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var accountId = job.Payload.AccountId;
        if (await accounts.GetAsync(accountId, cancellationToken).ConfigureAwait(false) is not { PendingRole: { } pending })
        {
            return;
        }

        var role = MemberRoles.FromName(pending);
        var roleName = role.ToName();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var find = new NpgsqlCommand(FindMember, connection, transaction))
        {
            find.Parameters.Add(Uuid(accountId.Value));
            if (await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        OrganizationId organizationId;
        await using (var find = new NpgsqlCommand(FindOrganization, connection, transaction))
        {
            organizationId = await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid id
                ? OrganizationId.From(id)
                : throw new JobRetryException(TimeSpan.FromSeconds(30)); // the claim's setup job has not made it yet
        }

        var now = time.GetUtcNow();
        var member = Member.Create(organizationId, accountId, role, now);
        await using (var insert = new NpgsqlCommand(InsertMember, connection, transaction))
        {
            insert.Parameters.Add(Uuid(member.Id.Value));
            insert.Parameters.Add(Uuid(organizationId.Value));
            insert.Parameters.Add(Uuid(accountId.Value));
            insert.Parameters.Add(new NpgsqlParameter { Value = role.ToName(), NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
            if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await outbox.WriteAsync(connection, transaction, MemberAdded.Definition, organizationId, null, null,
            new MemberAdded(member.Id, organizationId, accountId, role.ToName()), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(MemberAdded.Type, "member", member.Id.ToString(),
            MemberDiffs.After(accountId, role.ToName()), organizationId, null, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        LogAdded(logger, member.Id, roleName);
    }

    private static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    [LoggerMessage(Level = LogLevel.Information, Message = "Added the member {MemberId} with the role {Role}")]
    private static partial void LogAdded(ILogger logger, MemberId memberId, string role);
}

/// <summary>The audit diffs of member changes.</summary>
internal static class MemberDiffs
{
    /// <summary><c>{"before": null, "after": {"account_id": ..., "role": ...}}</c>.</summary>
    public static JsonElement After(AccountId accountId, string role) => Write(writer =>
    {
        writer.WriteNull("before");
        writer.WriteStartObject("after");
        writer.WriteString("account_id", accountId.ToString());
        writer.WriteString("role", role);
        writer.WriteEndObject();
    });

    /// <summary><c>{"before": {"account_id": ..., "role": ...}}</c>: a removed member.</summary>
    public static JsonElement Before(AccountId accountId, string role) => Write(writer =>
    {
        writer.WriteStartObject("before");
        writer.WriteString("account_id", accountId.ToString());
        writer.WriteString("role", role);
        writer.WriteEndObject();
    });

    /// <summary><c>{"before": {"role": ...}, "after": {"role": ...}}</c>.</summary>
    public static JsonElement RoleChange(string from, string to) => Write(writer =>
    {
        writer.WriteStartObject("before");
        writer.WriteString("role", from);
        writer.WriteEndObject();
        writer.WriteStartObject("after");
        writer.WriteString("role", to);
        writer.WriteEndObject();
    });

    private static JsonElement Write(Action<Utf8JsonWriter> body)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }
}
