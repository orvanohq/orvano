using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Projects.Domain;
using Orvano.Modules.Projects.Members;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Setup;

/// <summary>The <c>projects.setup_organization</c> job kind (spec 0010, "Organization").</summary>
internal static class SetupJobs
{
    /// <summary>Makes the first organization and the claiming account's <c>admin</c> member. Its payload is the claim.</summary>
    public static readonly JobDefinition<InstanceClaimed> SetupOrganization =
        new("projects.setup_organization", OrvanoJsonContext.Default.InstanceClaimed, new JobOptions { MaxConcurrency = 1 });

    /// <summary>One queued or running setup job per claiming account.</summary>
    public static string DedupeKey(AccountId accountId) => $"setup:{accountId}";

    public static Task<JobId?> EnqueueAsync(IJobQueue queue, NpgsqlConnection connection, NpgsqlTransaction transaction, InstanceClaimed claim, CancellationToken cancellationToken) =>
        queue.EnqueueAsync(connection, transaction, SetupOrganization, claim, new EnqueueOptions { DedupeKey = DedupeKey(claim.AccountId) }, cancellationToken);
}

/// <summary>
/// <c>projects_setup</c>: turns each <c>instance.claimed</c> into a <c>projects.setup_organization</c> job. Database
/// work only, safe to repeat (the job's dedupe key and the job itself both are).
/// </summary>
internal sealed class ProjectsSetupConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "projects_setup";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [InstanceClaimed.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            var claim = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.InstanceClaimed)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no instance.claimed payload.");
            await SetupJobs.EnqueueAsync(queue, context.Connection, context.Transaction, claim, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>projects.setup_organization</c>, in one transaction on the app login: when the account is a member already,
/// nothing; when an organization exists, only the member (a repair); else the organization and the member, both built
/// by their aggregates. Writes <c>organization.created</c> and <c>member.added</c> with audit rows, actor <c>system</c>.
/// </summary>
internal sealed partial class SetupOrganizationJob(
    NpgsqlDataSource database,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    TimeProvider time,
    ILogger<SetupOrganizationJob> logger) : IJobHandler<InstanceClaimed>
{
    // A constant key, so two runs never interleave even before a row exists to lock.
    private const string Lock = "SELECT pg_advisory_xact_lock(hashtext('orvano.projects.setup_organization'))";
    private const string FindMember = "SELECT 1 FROM projects.members WHERE account_id = $1";
    private const string FindOrganization = "SELECT id FROM projects.organizations ORDER BY created_at, id LIMIT 1";

    private const string InsertOrganization = """
        INSERT INTO projects.organizations (id, name, slug, created_at, updated_at) VALUES ($1, $2, $3, $4, $4)
        """;

    private const string InsertMember = """
        INSERT INTO projects.members (id, organization_id, account_id, role, created_at, updated_at) VALUES ($1, $2, $3, $4, $5, $5)
        """;

    public async Task HandleAsync(JobContext<InstanceClaimed> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var claim = job.Payload;
        var now = time.GetUtcNow();

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, Lock, cancellationToken).ConfigureAwait(false);

        await using (var find = new NpgsqlCommand(FindMember, connection, transaction))
        {
            find.Parameters.Add(Uuid(claim.AccountId.Value));
            if (await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        OrganizationId organizationId;
        await using (var find = new NpgsqlCommand(FindOrganization, connection, transaction))
        {
            var existing = await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            organizationId = existing is Guid id ? OrganizationId.From(id) : default;
        }

        if (organizationId == default)
        {
            var slug = OrganizationSlug.From(claim.OrganizationName);
            if (!Organization.TryCreate(claim.OrganizationName, slug, now, out var organization, out var reason))
            {
                throw new PermanentJobException($"The claimed organization name cannot make an organization: {reason}");
            }

            organizationId = organization.Id;
            await using (var insert = new NpgsqlCommand(InsertOrganization, connection, transaction))
            {
                insert.Parameters.Add(Uuid(organization.Id.Value));
                insert.Parameters.Add(Text(organization.Name));
                insert.Parameters.Add(Text(organization.Slug));
                insert.Parameters.Add(Time(now));
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await outbox.WriteAsync(connection, transaction, OrganizationCreated.Definition, organization.Id, null, null,
                new OrganizationCreated(organization.Id, organization.Name, organization.Slug), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, transaction, new AuditEntry(OrganizationCreated.Type, "organization", organization.Id.ToString(),
                Diff(writer =>
                {
                    writer.WriteString("name", organization.Name);
                    writer.WriteString("slug", organization.Slug);
                }), organization.Id, null, now), cancellationToken).ConfigureAwait(false);
        }

        var member = Member.Create(organizationId, claim.AccountId, MemberRole.Admin, now);
        await using (var insert = new NpgsqlCommand(InsertMember, connection, transaction))
        {
            insert.Parameters.Add(Uuid(member.Id.Value));
            insert.Parameters.Add(Uuid(member.OrganizationId.Value));
            insert.Parameters.Add(Uuid(member.AccountId.Value));
            insert.Parameters.Add(Text(member.Role.ToName()));
            insert.Parameters.Add(Time(now));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, transaction, MemberAdded.Definition, organizationId, null, null,
            new MemberAdded(member.Id, organizationId, member.AccountId, member.Role.ToName()), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(MemberAdded.Type, "member", member.Id.ToString(),
            Diff(writer =>
            {
                writer.WriteString("account_id", member.AccountId.ToString());
                writer.WriteString("role", member.Role.ToName());
            }), organizationId, null, now), cancellationToken).ConfigureAwait(false);

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        LogSetUp(logger, organizationId, member.AccountId);
    }

    internal static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // {"before": null, "after": {...}}: a created row.
    private static JsonElement Diff(Action<Utf8JsonWriter> after)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNull("before");
            writer.WriteStartObject("after");
            after(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Set up the organization {OrganizationId} with the admin account {AccountId}")]
    private static partial void LogSetUp(ILogger logger, OrganizationId organizationId, AccountId accountId);
}

/// <summary>
/// The Projects startup step for first run (spec 0010, "Repair at start"): when the instance is claimed and the
/// claiming account is no member yet, the setup job is queued again, so a dead or lost job is redone by a restart.
/// </summary>
internal sealed partial class SetupRepair(NpgsqlDataSource database, IJobQueue queue, ChangeCommitter committer, IServiceProvider services, ILogger<SetupRepair> logger)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // The Auth module implements the claim; a host without it has nothing to repair.
        if (services.GetService<IInstanceClaim>() is not { } instance
            || await instance.GetAsync(cancellationToken).ConfigureAwait(false) is not { } claim)
        {
            return;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var find = new NpgsqlCommand("SELECT 1 FROM projects.members WHERE account_id = $1", connection, transaction))
        {
            find.Parameters.Add(SetupOrganizationJob.Uuid(claim.AccountId.Value));
            if (await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        var queued = await SetupJobs.EnqueueAsync(queue, connection, transaction, new InstanceClaimed(claim.AccountId, claim.OrganizationName), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        LogRepair(logger, claim.AccountId, queued is not null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The instance was claimed by {AccountId}, but no organization member exists for it; queued the setup job again: {Queued}")]
    private static partial void LogRepair(ILogger logger, AccountId accountId, bool queued);
}
