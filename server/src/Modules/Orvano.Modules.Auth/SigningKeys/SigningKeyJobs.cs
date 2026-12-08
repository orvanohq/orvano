using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.SigningKeys;

/// <summary>The payload of the signing key jobs: the project from <c>project.created</c> or <c>project.deleted</c>.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="OrganizationId">Its organization.</param>
internal sealed record ProjectRef(ProjectId ProjectId, OrganizationId OrganizationId);

/// <summary>The JSON metadata of the signing key job payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ProjectRef))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class SigningKeyJsonContext : JsonSerializerContext;

/// <summary>The three signing key job kinds of spec 0012 ("Signing key").</summary>
internal static class SigningKeyJobs
{
    public const string Purpose = "auth.signing_key";

    public static readonly JobDefinition<ProjectRef> Create =
        new("auth.create_signing_key", SigningKeyJsonContext.Default.ProjectRef, new JobOptions());

    public static readonly JobDefinition<ProjectRef> ForgetProject =
        new("auth.forget_project", SigningKeyJsonContext.Default.ProjectRef, new JobOptions());

    public static readonly JobDefinition<NoPayload> Repair =
        new("auth.repair_signing_keys", SigningKeyJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    public static Task<JobId?> EnqueueCreateAsync(IJobQueue queue, NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectRef project, CancellationToken cancellationToken) =>
        queue.EnqueueAsync(connection, transaction, Create, project,
            new EnqueueOptions { DedupeKey = $"signing_key:{project.ProjectId}", OrganizationId = project.OrganizationId, ProjectId = project.ProjectId }, cancellationToken);

    public static Task<JobId?> EnqueueForgetAsync(IJobQueue queue, NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectRef project, CancellationToken cancellationToken) =>
        queue.EnqueueAsync(connection, transaction, ForgetProject, project,
            new EnqueueOptions { DedupeKey = $"forget_project:{project.ProjectId}", OrganizationId = project.OrganizationId, ProjectId = project.ProjectId }, cancellationToken);

    /// <summary>Sets <c>orvano.project_id</c> for the transaction, so the project wall on <c>auth.signing_keys</c> opens for this project only.</summary>
    public static async Task UseProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = projectId.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    public static JsonElement Diff(string side, string algorithm, SigningKeyId kid)
    {
        IReadOnlyList<(string Name, object? Value)> fields = [("algorithm", algorithm), ("kid", kid.ToString())];
        return side == "before" ? AuditDiff.Of(fields, null) : AuditDiff.Of(null, fields);
    }
}

/// <summary>
/// <c>auth_projects</c> (spec 0012): queues <c>auth.create_signing_key</c> on <c>project.created</c> and
/// <c>auth.forget_project</c> on <c>project.deleted</c>, in its own transaction. Database work only, safe to repeat.
/// </summary>
internal sealed class AuthProjectsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "auth_projects";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [ProjectCreated.Definition, ProjectDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            switch (recorded.Event.Type)
            {
                case ProjectCreated.Type:
                    var created = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.ProjectCreated)
                        ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no project.created payload.");
                    await SigningKeyJobs.EnqueueCreateAsync(queue, context.Connection, context.Transaction, new ProjectRef(created.ProjectId, created.OrganizationId), cancellationToken).ConfigureAwait(false);
                    break;

                case ProjectDeleted.Type:
                    var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.ProjectDeleted)
                        ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no project.deleted payload.");
                    await SigningKeyJobs.EnqueueForgetAsync(queue, context.Connection, context.Transaction, new ProjectRef(deleted.ProjectId, deleted.OrganizationId), cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }
}

/// <summary>
/// <c>auth.create_signing_key</c> (spec 0012, changed by spec 0016), one transaction on the app login: hold the project
/// (gone: nothing), then <see cref="SigningKeyStore.EnsureCurrentAsync"/>, which makes a key only when the project has
/// no current one, under the project's signing key lock. Safe to run twice.
/// </summary>
internal sealed class CreateSigningKeyJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    SigningKeyStore store,
    ChangeCommitter committer,
    TimeProvider time) : IJobHandler<ProjectRef>
{
    public async Task HandleAsync(JobContext<ProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (projectId, organizationId) = (job.Payload.ProjectId, job.Payload.OrganizationId);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);

        // While held, the project cannot be deleted, so no data key is made for a project already gone.
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await store.EnsureCurrentAsync(connection, transaction, projectId, organizationId, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The public key as a JWK: P-256 coordinates as base64url, the key's ID as <c>kid</c>.</summary>
    internal static string PublicJwk(ECParameters parameters, SigningKeyId id)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("kty", "EC");
            writer.WriteString("crv", "P-256");
            writer.WriteString("x", Base64Url.EncodeToString(parameters.Q.X));
            writer.WriteString("y", Base64Url.EncodeToString(parameters.Q.Y));
            writer.WriteString("kid", id.ToString());
            writer.WriteString("alg", SigningKey.Es256);
            writer.WriteString("use", "sig");
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

}

/// <summary>
/// <c>auth.forget_project</c> (spec 0012, widened by specs 0016, 0018, 0021, 0022, 0025 and 0026): removes a deleted project's Auth rows. Its
/// user sessions, email tokens, sign in failure counts, sign in tokens, OAuth flows and providers, used ID tokens, identities, security settings and users go with no events of their own (<c>project.deleted</c> is the event); each signing key writes
/// <c>signing_key.deleted</c> with an audit row. Later Auth features add their own project rows here.
/// </summary>
internal sealed class ForgetProjectJob(
    NpgsqlDataSource database,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    Orvano.Modules.Auth.UserSessions.Tokens.PublicKeyCache publicKeys,
    SigningKeySigner signer,
    Orvano.Modules.Auth.Security.SecuritySettingsCache securitySettings,
    Orvano.Modules.Auth.SignInMethods.SignInMethodsCache signInMethods,
    TimeProvider time) : IJobHandler<ProjectRef>
{
    private const string DeleteSessions = "DELETE FROM auth.user_sessions WHERE project_id = $1";
    private const string DeleteEmailTokens = "DELETE FROM auth.email_tokens WHERE project_id = $1";
    private const string DeleteSignInFailures = "DELETE FROM auth.user_sign_in_failures WHERE project_id = $1";
    private const string DeleteSignInTokens = "DELETE FROM auth.sign_in_tokens WHERE project_id = $1";
    private const string DeleteOAuthFlows = "DELETE FROM auth.oauth_flows WHERE project_id = $1";
    private const string DeleteOAuthProviders = "DELETE FROM auth.oauth_providers WHERE project_id = $1";
    private const string DeleteUsedIdTokens = "DELETE FROM auth.used_id_tokens WHERE project_id = $1";
    private const string DeleteIdentities = "DELETE FROM auth.user_identities WHERE project_id = $1";
    private const string DeleteUsers = "DELETE FROM auth.users WHERE project_id = $1";
    private const string DeleteSecuritySettings = "DELETE FROM auth.security_settings WHERE project_id = $1";
    private const string DeleteSignInMethods = "DELETE FROM auth.sign_in_methods WHERE project_id = $1";

    private const string Delete = "DELETE FROM auth.signing_keys WHERE project_id = $1 RETURNING id, algorithm";

    public async Task HandleAsync(JobContext<ProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (projectId, organizationId) = (job.Payload.ProjectId, job.Payload.OrganizationId);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);

        foreach (var statement in new[] { DeleteSessions, DeleteEmailTokens, DeleteSignInFailures, DeleteSignInTokens, DeleteOAuthFlows, DeleteOAuthProviders, DeleteUsedIdTokens, DeleteIdentities, DeleteUsers, DeleteSecuritySettings, DeleteSignInMethods })
        {
            await using var command = new NpgsqlCommand(statement, connection, transaction);
            command.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var removed = new List<(SigningKeyId Id, string Algorithm)>();
        await using (var delete = new NpgsqlCommand(Delete, connection, transaction))
        {
            delete.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
            await using var reader = await delete.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                removed.Add((SigningKeyId.From(reader.GetGuid(0)), reader.GetString(1)));
            }
        }

        foreach (var (id, algorithm) in removed)
        {
            await outbox.WriteAsync(connection, transaction, SigningKeyDeleted.Definition, organizationId, projectId, null,
                new SigningKeyDeleted(id, projectId), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, transaction, new AuditEntry(SigningKeyDeleted.Type, "signing_key", id.ToString(),
                SigningKeyJobs.Diff("before", algorithm, id), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        publicKeys.Forget(projectId);
        signer.Forget(projectId);
        securitySettings.Drop(projectId);
        signInMethods.Drop(projectId);
    }
}

/// <summary>
/// <c>auth.repair_signing_keys</c> (spec 0012): for every project, in a short transaction under that project's wall,
/// queues <c>auth.create_signing_key</c> (its usual dedupe key) when the project has no current key (spec 0016).
/// </summary>
internal sealed partial class RepairSigningKeysJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IJobQueue queue,
    ChangeCommitter committer,
    ILogger<RepairSigningKeysJob> logger) : IJobHandler<NoPayload>
{
    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var queued = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
            await using (var exists = new NpgsqlCommand("SELECT 1 FROM auth.signing_keys WHERE project_id = $1 AND retires_at IS NULL", connection, transaction))
            {
                exists.Parameters.Add(SigningKeyJobs.Uuid(project.Id.Value));
                if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null
                    && await SigningKeyJobs.EnqueueCreateAsync(queue, connection, transaction, new ProjectRef(project.Id, project.OrganizationId), cancellationToken).ConfigureAwait(false) is not null)
                {
                    queued++;
                }
            }

            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        }

        if (queued > 0)
        {
            LogQueued(logger, queued);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Queued a signing key for {Count} projects that had none")]
    private static partial void LogQueued(ILogger logger, int count);
}

/// <summary>
/// The Auth module's startup task (spec 0012): only queues one <c>auth.repair_signing_keys</c> job, so startup, which
/// runs under the advisory lock, does no work per project. An instance with no project has nothing to repair and queues
/// nothing.
/// </summary>
internal sealed class SigningKeyRepair(NpgsqlDataSource database, IProjectDirectory projects, IJobQueue queue, ChangeCommitter committer)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if ((await projects.ListAsync(cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            return;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await queue.EnqueueAsync(connection, transaction, SigningKeyJobs.Repair, NoPayload.Value,
            new EnqueueOptions { DedupeKey = "repair_signing_keys" }, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
    }
}
