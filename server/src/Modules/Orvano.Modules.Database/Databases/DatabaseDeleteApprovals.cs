using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Databases;

/// <summary>
/// The <c>database_delete</c> kind of approval (spec 0094, AC-8): the check reads the database and its schema version on
/// the app login without locks (a gone database is runnable: its own <c>database.deleted</c> settles the approval); the
/// run deletes it through <see cref="DatabaseDeletion"/> as the approving person, inside the delete's own locks, only
/// while its ID, name and schema version still hash to the digest.
/// </summary>
internal sealed class DatabaseDeleteApprovalTarget(
    NpgsqlDataSource database,
    DatabaseSchemas schemas,
    DatabaseDeletion deletion,
    IProjectDirectory projects,
    ChangeCommitter committer) : IApprovalTarget
{
    public string Kind => ApprovalKinds.DatabaseDelete;

    public string RequiredScope => ApiScopes.DatabaseWrite;

    public async Task<ApprovalTargetCheck> CheckAsync(ProjectId projectId, Guid targetId, byte[] digest, ApprovalId approvalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        var id = DatabaseId.From(targetId);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var name = await DatabaseDirectory.NameOfAsync(connection, transaction, projectId, id, cancellationToken).ConfigureAwait(false);
        if (name is null)
        {
            return ApprovalTargetCheck.Runnable;
        }

        var schema = await SchemaStore.ReadAsync(connection, transaction, projectId, id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApprovalDigests.Matches(DatabaseDeletion.Digest(id, name, schema.Version), digest) ? ApprovalTargetCheck.Runnable : Changed(name);
    }

    public async Task<ApprovalRunResult> RunAsync(ApprovalRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var id = DatabaseId.From(run.TargetId);
        await using var connection = await schemas.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, run.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return ApprovalRunResult.Refused(ProjectErrors.ProjectNotFound, $"The project {run.ProjectId} no longer exists.");
        }

        await DbMetaSql.UseProjectAsync(connection, transaction, run.ProjectId, cancellationToken).ConfigureAwait(false);
        var name = await DatabaseDirectory.NameOfAsync(connection, transaction, run.ProjectId, id, cancellationToken).ConfigureAwait(false);
        if (name is null)
        {
            // Its own delete event settles this approval (spec 0067's rule): a retry after this approval's own delete heals it.
            return ApprovalRunResult.Refused(DatabaseErrors.DatabaseNotFound, $"The database {id} no longer exists.");
        }

        var outcome = await deletion.DeleteAsync(connection, transaction, run.ProjectId, run.OrganizationId, name, (run.ApprovalId, run.Digest), cancellationToken)
            .ConfigureAwait(false);
        if (outcome.VoidReason is { } reason)
        {
            return ApprovalRunResult.Void(reason, Changed(name).Detail!);
        }

        if (outcome.Deleted is null)
        {
            var refusal = outcome.Refusal!;
            var retryAfter = refusal.Headers is { } headers && headers.TryGetValue("Retry-After", out var seconds)
                ? int.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture)
                : (int?)null;
            return ApprovalRunResult.Refused(refusal.Definition, refusal.Detail, retryAfter);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return ApprovalRunResult.Done;
    }

    private static ApprovalTargetCheck Changed(string name) =>
        new(ApprovalVoidReasons.TargetChanged, $"The schema of the database {name} changed since the delete was asked for.");
}
