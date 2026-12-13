using Npgsql;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Builds;

/// <summary>A <c>functions.builds</c> row as the handlers and jobs read it.</summary>
internal sealed record BuildRow(
    BuildId Id,
    ProjectId ProjectId,
    FunctionId FunctionId,
    string Runtime,
    string BaseImage,
    string? BaseImageId,
    string? ImageId,
    string Status,
    string? FailureReason,
    long? ExitCode,
    string SourceFormat,
    long SourceBytes,
    string SourceSha256,
    int LogLines,
    long LogBytes,
    bool LogTruncated,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    bool Deploy,
    DeploymentId? DeploymentId,
    FunctionBuildGit? Git = null)
{
    public bool IsActive => BuildStatus.IsActive(Status);

    public long? DurationMs => StartedAt is { } started && FinishedAt is { } finished ? (long)(finished - started).TotalMilliseconds : null;

    public FunctionBuild ToWire(string functionName) => new(
        Id, functionName, Runtime, BaseImage, BaseImageId, BuildStatus.Parse(Status),
        FailureReason is { } reason ? new FunctionBuildFailure(reason, ExitCode) : null,
        SourceBytes, SourceSha256, LogLines, LogTruncated, CreatedAt, StartedAt, FinishedAt, DurationMs, Deploy, DeploymentId, Git);
}

/// <summary>The build status words.</summary>
internal static class BuildStatus
{
    public const string Queued = "queued";
    public const string Building = "building";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Canceled = "canceled";

    public static bool IsActive(string status) => status is Queued or Building;

    public static FunctionBuildStatus Parse(string status) => status switch
    {
        Queued => FunctionBuildStatus.Queued,
        Building => FunctionBuildStatus.Building,
        Succeeded => FunctionBuildStatus.Succeeded,
        Failed => FunctionBuildStatus.Failed,
        Canceled => FunctionBuildStatus.Canceled,
        _ => throw new InvalidOperationException($"The stored build status '{status}' is not known."),
    };
}

/// <summary>Reads and writes <c>functions.builds</c> with raw SQL in the caller's transaction.</summary>
internal static class BuildStore
{
    public const string Columns =
        "b.id, b.project_id, b.function_id, b.runtime, b.base_image, b.base_image_id, b.image_id, b.status, b.failure_reason, b.exit_code, " +
        "b.source_format, b.source_bytes, b.source_sha256, b.log_lines, b.log_bytes, b.log_truncated, b.created_at, b.started_at, b.finished_at, " +
        "b.deploy, (SELECT d.id FROM functions.deployments d WHERE d.build_id = b.id), b.git_repository, b.git_branch, b.git_commit, b.git_pushed_at";

    /// <summary>How many columns <see cref="Columns"/> reads.</summary>
    public const int ColumnCount = 25;

    public static BuildRow Read(NpgsqlDataReader r, int at = 0) => new(
        BuildId.From(r.GetGuid(at)), ProjectId.From(r.GetGuid(at + 1)), FunctionId.From(r.GetGuid(at + 2)), r.GetString(at + 3), r.GetString(at + 4),
        FunctionsSql.TextOrNull(r, at + 5), FunctionsSql.TextOrNull(r, at + 6), r.GetString(at + 7), FunctionsSql.TextOrNull(r, at + 8),
        FunctionsSql.LongOrNull(r, at + 9), r.GetString(at + 10), r.GetInt64(at + 11), r.GetString(at + 12), r.GetInt32(at + 13), r.GetInt64(at + 14),
        r.GetBoolean(at + 15), r.GetFieldValue<DateTimeOffset>(at + 16), FunctionsSql.TimeOrNull(r, at + 17), FunctionsSql.TimeOrNull(r, at + 18),
        r.GetBoolean(at + 19), r.IsDBNull(at + 20) ? null : Wire.Ids.DeploymentId.From(r.GetGuid(at + 20)),
        r.IsDBNull(at + 21) ? null : new FunctionBuildGit(r.GetString(at + 21), r.GetString(at + 22), r.GetString(at + 23), r.GetFieldValue<DateTimeOffset>(at + 24)));

    /// <summary>
    /// The build of the function (or of any function when <paramref name="functionId"/> is null) in the project, or null.
    /// <paramref name="lockClause"/> is empty, <c>FOR UPDATE</c> or <c>FOR SHARE</c>.
    /// </summary>
    public static async Task<BuildRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, BuildId buildId,
        FunctionId? functionId, CancellationToken cancellationToken, string lockClause = "")
    {
        await using var command = FunctionsSql.Command(
            $"SELECT {Columns} FROM functions.builds b WHERE b.id = $1 AND b.project_id = $2 AND ($3::uuid IS NULL OR b.function_id = $3) {lockClause}",
            connection, transaction, FunctionsSql.Uuid(buildId.Value), FunctionsSql.Uuid(projectId.Value),
            new NpgsqlParameter { Value = functionId is { } f ? f.Value : DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The project's queued and building builds, or only its building ones.</summary>
    public static async Task<long> CountActiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, bool buildingOnly,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command(
            buildingOnly
                ? "SELECT count(*) FROM functions.builds WHERE project_id = $1 AND status = 'building'"
                : "SELECT count(*) FROM functions.builds WHERE project_id = $1 AND status IN ('queued', 'building')",
            connection, transaction, FunctionsSql.Uuid(projectId.Value));
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    /// <summary>
    /// Moves an active build to a final status, conditional on the status it leaves; false when another writer moved it
    /// first. Sets <c>finished_at</c>, and on success the image IDs.
    /// </summary>
    public static async Task<bool> FinishAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BuildId buildId, string expected, string status,
        string? reason, long? exitCode, string? imageId, string? baseImageId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            UPDATE functions.builds
               SET status = $3, failure_reason = $4, exit_code = $5, image_id = $6, base_image_id = COALESCE($7, base_image_id), finished_at = $8
             WHERE id = $1 AND status = $2
            """, connection, transaction, FunctionsSql.Uuid(buildId.Value), FunctionsSql.Text(expected), FunctionsSql.Text(status),
            FunctionsSql.Text(reason), FunctionsSql.Long(exitCode), FunctionsSql.Text(imageId), FunctionsSql.Text(baseImageId), FunctionsSql.Time(now));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Writes a build event and its audit row (spec 0055, AC-14): the audit diff is the status before and after.</summary>
    public static async Task WriteEventAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Wire.Events.EventDefinition<FunctionBuildChanged> definition, OrganizationId? organizationId, BuildRow build, string functionName, string? statusBefore,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var final = !build.IsActive;
        var payload = new FunctionBuildChanged(build.Id, build.FunctionId, functionName, build.Runtime, build.BaseImage, build.Status,
            final ? build.FailureReason : null, final ? build.ExitCode : null, final ? build.DurationMs : null, build.Deploy, build.SourceFormat, build.Git?.Commit);
        await outbox.WriteAsync(connection, transaction, definition, organizationId, build.ProjectId, null, payload, now, cancellationToken).ConfigureAwait(false);
        var deleted = definition.Type == FunctionBuildChanged.DeletedType;
        await audit.WriteAsync(connection, transaction, new AuditEntry(definition.Type, "function_build", build.Id.ToString(),
            AuditDiff.Of(statusBefore is null ? null : [("status", statusBefore)], deleted ? null : [("status", build.Status)]),
            organizationId, build.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }
}
