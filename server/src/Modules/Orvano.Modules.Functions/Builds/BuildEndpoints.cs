using System.ComponentModel;
using System.Data;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Functions.Builds;

/// <summary>
/// The upload body of <c>function_build.create</c>: <c>multipart/form-data</c> with exactly one file part named
/// <c>source</c>, a zip or a gzipped tar of the function's folder. Only the contract reads this type; the handler streams
/// the body itself.
/// </summary>
internal sealed class BuildSourceForm
{
    /// <summary>The function's folder as a zip or a .tar.gz. Its first bytes decide the format, never its declared type.</summary>
    public required Stream Source { get; init; }
}

/// <summary>The <c>/v1/functions/{function}/builds</c> endpoints (spec 0055, AC-6, AC-8 and AC-9).</summary>
internal static class BuildEndpoints
{
    public const long MultipartOverhead = 1024 * 1024;

    public const int MaxPartHeaderBytes = 16 * 1024;

    public const int MaxLogLimit = 1000;

    public const int DefaultLogLimit = 500;

    public const int MaxWaitSeconds = 25;

    public const int MaxLogPageBytes = 1024 * 1024;

    private const string Multipart = "multipart/form-data";

    private const string AnyType = "*/*";

    private const string ListBuildsTool = """
        List one function's builds, newest first, one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor for the next page). Each shows its ID, runtime, the exact base image, its status (queued, building, succeeded, failed, canceled), the failure reason and exit code when it failed, the source size, how many log lines it has, and when it was created, started and finished.
        """;

    private const string LogsTool = """
        Read one build's log lines in order, after a sequence number (after, default 0), at most limit lines (1 to 1000, default 500). Each line has its seq, its stream (stdout, stderr, or system for Orvano's own lines) and its text. next_after is the seq to pass as after for the next read; done is true once the build has ended and every line was read. Pass wait (1 to 25 seconds) to wait for new lines while the build runs. A failed build's last lines usually say why.
        """;

    public static void Map(RouteGroupBuilder functions, long maxUploadBody)
    {
        var builds = functions.MapGroup("/{function}/builds");
        builds.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function_build.create")
            .WithSummary("Upload a function's folder as a zip or a gzipped tar in a multipart/form-data part named source, and queue its build on the function's runtime. With deploy=true, a success makes a deployment.")
            .Accepts<BuildSourceForm>(Multipart, AnyType)
            .WithStreamedBody(maxUploadBody)
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.BuildLimitReached,
                FunctionsErrors.SourceInvalid, FunctionsErrors.SourceTooLarge, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed);

        builds.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_build.list")
            .WithSummary("List a function's builds, newest first.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound)
            .McpTool("list_function_builds", "List function builds", ListBuildsTool);

        builds.MapGet("/{build}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_build.get")
            .WithSummary("Get one build of a function: its status, failure, base image, source size and times.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.BuildNotFound);

        builds.MapGet("/{build}/logs", LogsAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_build.logs")
            .WithSummary("Read a build's log lines after a sequence number; with wait, wait up to 25 seconds for new lines while it runs.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.BuildNotFound)
            .McpTool("get_function_build_logs", "Read a build's log", LogsTool);

        builds.MapPost("/{build}/cancel", CancelAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function_build.cancel")
            .WithSummary("Cancel a queued or running build. A running build's container stops within seconds.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.BuildNotFound,
                FunctionsErrors.BuildFinished, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed);

        builds.MapDelete("/{build}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("function_build.delete")
            .WithSummary("Delete a finished build with its log and image. A build with a deployment is deleted only with its deployment.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.BuildNotFound,
                FunctionsErrors.BuildActive, FunctionsErrors.BuildDeployed, AccessErrors.CsrfFailed);
    }

    private static ProblemResult BuildNotFound(string build) =>
        FunctionsErrors.BuildNotFound.Problem($"The function has no build '{build}'.");

    private static async Task<Results<Created<FunctionBuild>, ProblemResult>> CreateAsync(
        [FromRoute(Name = "function")] string name,
        [Description("true to make a deployment of the build when it succeeds, active unless a newer build's deployment is; default false.")]
        [FromQuery(Name = "deploy")] bool? deploy,
        HttpContext context,
        FunctionsDbContext db,
        ITenantContext tenant,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IJobQueue queue,
        IDryRunContext dryRun,
        SourceFiles sources,
        RuntimeImages images,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (deploy == true && InvokeRules.IsAgentUnderRules(tenant, context))
        {
            return InvokeRules.AdminRequired("An upload with deploy=true changes the code a function runs");
        }

        var settings = options.Value.Builds;
        var projectId = FunctionsSql.ProjectOf(tenant);

        // Before a byte of the body: the function exists and the project has room for one more active build.
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            if (await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false) is null)
            {
                return FunctionEndpoints.NotFound(name);
            }

            if (await ActiveCapAsync(connection, raw, projectId, settings.MaxActivePerProject, cancellationToken).ConfigureAwait(false) is { } full)
            {
                return full;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (context.Request.Headers.ContainsKey(ApiHeaders.IdempotencyKey) && context.Request.ContentLength is null)
        {
            return FunctionsErrors.SourceInvalid.Problem(
                "An upload with Idempotency-Key needs a Content-Length, since the key covers the body's length rather than its bytes.");
        }

        if (context.Request.ContentLength is { } length && length > settings.MaxUploadBytes + MultipartOverhead)
        {
            return TooLarge(SourceTooLargeException.Upload());
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = settings.MaxUploadBytes + MultipartOverhead;
        }

        var (tempPath, tempStream) = sources.CreateTemp();
        var handedOff = false;
        try
        {
            PackedSource packed;
            await using (tempStream.ConfigureAwait(false))
            {
                var read = await ReadSourceAsync(context, tempStream, sources.Temp,
                    new SourceLimits(settings.MaxUploadBytes, settings.MaxSourceBytes, settings.MaxSourceEntries), cancellationToken).ConfigureAwait(false);
                if (read.Problem is { } refused)
                {
                    return refused;
                }

                packed = read.Packed!;
            }

            handedOff = true;
            return await QueueBuildAsync(new BuildQueue(db, tenant, projects, outbox, audit, queue, dryRun, sources, images, options, time), name, tempPath, packed,
                deploy ?? false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!handedOff)
            {
                SourceFiles.TryDelete(tempPath);
            }
        }
    }

    /// <summary>
    /// Stores a checked source tar waiting at <paramref name="tempPath"/> as a new queued build of the function, with its
    /// job, event and audit row (spec 0055, AC-6; spec 0060, AC-2 and AC-3). Owns the temporary file: it is placed or deleted.
    /// </summary>
    internal static async Task<Results<Created<FunctionBuild>, ProblemResult>> QueueBuildAsync(BuildQueue q, string name, string tempPath, PackedSource packed,
        bool deploy, CancellationToken cancellationToken)
    {
        var placed = false;
        var projectId = FunctionsSql.ProjectOf(q.Tenant);
        var settings = q.Options.Value.Builds;
        try
        {
            var now = q.Time.GetUtcNow();
            var buildId = BuildId.New();
            await using var transaction = await q.Db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = FunctionsSql.Raw(q.Db, transaction);
            if (!await q.Projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
            {
                return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
            }

            var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR SHARE").ConfigureAwait(false);
            if (function is null)
            {
                return FunctionEndpoints.NotFound(name);
            }

            if (await ActiveCapAsync(connection, raw, projectId, settings.MaxActivePerProject, cancellationToken).ConfigureAwait(false) is { } full)
            {
                return full;
            }

            var runtime = FunctionRuntimes.Find(function.Runtime)!;
            var build = new BuildRow(buildId, projectId, function.Id, runtime.Id, q.Images.Reference(runtime), null, null, BuildStatus.Queued, null, null,
                packed.FormatName, packed.Bytes, packed.Sha256, 0, 0, false, now, null, null, deploy, null);
            await using (var insert = FunctionsSql.Command("""
                INSERT INTO functions.builds (id, project_id, function_id, runtime, base_image, status, source_format, source_bytes, source_sha256, created_at, deploy)
                VALUES ($1, $2, $3, $4, $5, 'queued', $6, $7, $8, $9, $10)
                """, connection, raw, FunctionsSql.Uuid(build.Id.Value), FunctionsSql.Uuid(projectId.Value), FunctionsSql.Uuid(function.Id.Value),
                FunctionsSql.Text(build.Runtime), FunctionsSql.Text(build.BaseImage), FunctionsSql.Text(build.SourceFormat), FunctionsSql.Long(build.SourceBytes),
                FunctionsSql.Text(build.SourceSha256), FunctionsSql.Time(now), FunctionsSql.Bool(deploy)))
            {
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await q.Queue.EnqueueAsync(connection, raw, FunctionsJobs.RunBuild, new RunBuild(projectId, build.Id),
                new EnqueueOptions { DedupeKey = $"functions.run_build:{build.Id}", OrganizationId = q.Tenant.OrganizationId, ProjectId = projectId },
                cancellationToken).ConfigureAwait(false);
            await BuildStore.WriteEventAsync(q.Outbox, q.Audit, connection, raw, FunctionBuildChanged.Created, q.Tenant.OrganizationId, build, function.Name, null, now,
                cancellationToken).ConfigureAwait(false);
            if (q.DryRun.Active)
            {
                q.DryRun.RecordFile(q.Sources.PathOf(projectId, build.Id), "create");
            }
            else
            {
                q.Sources.Place(tempPath, projectId, build.Id);
                placed = true;
            }

            try
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (CommitFailure.ProvesRollback(exception))
            {
                // Any other failed commit may have gone through: the source stays, and the trim removes it if no build names it.
                if (placed)
                {
                    q.Sources.Delete(projectId, build.Id);
                }

                throw;
            }

            return ApiResults.Created($"/v1/functions/{function.Name}/builds/{build.Id}", build.ToWire(function.Name));
        }
        finally
        {
            if (!placed)
            {
                SourceFiles.TryDelete(tempPath);
            }
        }
    }

    /// <summary>Reads the one <c>source</c> part into <paramref name="output"/> through <see cref="SourcePackage"/>.</summary>
    private static async Task<(PackedSource? Packed, ProblemResult? Problem)> ReadSourceAsync(HttpContext context, Stream output, string scratch, SourceLimits limits,
        CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var media)
            || !media.MediaType.Equals(Multipart, StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(media.Boundary).Value is not { Length: > 0 and <= 70 } boundary)
        {
            return (null, Invalid("The upload is a multipart/form-data body with exactly one file part named source."));
        }

        var reader = new MultipartReader(boundary, context.Request.Body) { HeadersCountLimit = 16, HeadersLengthLimit = MaxPartHeaderBytes };
        try
        {
            var section = await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false);
            if (section is null
                || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)
                || HeaderUtilities.RemoveQuotes(disposition.Name).Value != "source")
            {
                return (null, Invalid("The upload holds exactly one part: a file part named source."));
            }

            var packed = await SourcePackage.PackAsync(section.Body, output, scratch, limits, cancellationToken).ConfigureAwait(false);
            if (await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                return (null, Invalid("The upload holds exactly one part: a file part named source."));
            }

            return (packed, null);
        }
        catch (SourceRefusedException refused)
        {
            return (null, Invalid($"The source breaks a rule: {refused.Message}."));
        }
        catch (SourceTooLargeException tooLarge)
        {
            return (null, TooLarge(tooLarge));
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, TooLarge(SourceTooLargeException.Upload()));
        }
        catch (InvalidDataException)
        {
            return (null, Invalid("The body is not readable multipart/form-data."));
        }
    }

    private static ProblemResult Invalid(string detail) => FunctionsErrors.SourceInvalid.Problem(detail);

    private static ProblemResult TooLarge(SourceTooLargeException e) => FunctionsErrors.SourceTooLarge.Problem(e.Message);

    private static async Task<ProblemResult?> ActiveCapAsync(NpgsqlConnection connection, NpgsqlTransaction raw, ProjectId projectId, int max,
        CancellationToken cancellationToken)
    {
        await FunctionsSql.LockBuildsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var active = await BuildStore.CountActiveAsync(connection, raw, projectId, buildingOnly: false, cancellationToken).ConfigureAwait(false);
        return active >= max
            ? FunctionsErrors.BuildLimitReached.Problem($"The project already has {active} queued or running builds, the most this instance allows (Functions:Builds:MaxActivePerProject).")
            : null;
    }

    private static async Task<Results<Ok<Page<FunctionBuild>>, ProblemResult>> ListAsync(
        [FromRoute(Name = "function")] string name,
        PageRequest page,
        FunctionsDbContext db,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? afterTime = null;
        Guid? afterId = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || !keys[0].TryGetDateTimeOffset(out var at)
                || keys[1].ValueKind != JsonValueKind.String || !BuildId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            (afterTime, afterId) = (at, id.Value);
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        var rows = new List<BuildRow>();
        await using (var command = FunctionsSql.Command($"""
            SELECT {BuildStore.Columns} FROM functions.builds b
             WHERE b.function_id = $1 AND b.project_id = $2 AND ($3::timestamptz IS NULL OR (b.created_at, b.id) < ($3::timestamptz, $4::uuid))
             ORDER BY b.created_at DESC, b.id DESC LIMIT $5
            """, connection, raw, FunctionsSql.Uuid(function.Id.Value), FunctionsSql.Uuid(projectId.Value), FunctionsSql.Time(afterTime),
            new NpgsqlParameter { Value = afterId is { } g ? g : DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid }, FunctionsSql.Int(page.Limit + 1)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(BuildStore.Read(reader));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => r.ToWire(function.Name))], b => [b.CreatedAt, b.Id]));
    }

    private static async Task<Results<Ok<FunctionBuild>, ProblemResult>> GetAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "build")] string build,
        FunctionsDbContext db,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var (function, row, problem) = await FindAsync(connection, raw, projectId, name, build, "", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return problem ?? (Results<Ok<FunctionBuild>, ProblemResult>)TypedResults.Ok(row!.ToWire(function!.Name));
    }

    private static async Task<Results<Ok<FunctionBuildLogPage>, ProblemResult>> LogsAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "build")] string build,
        [Description("Return lines after this sequence number (0 or more, default 0): pass the last answer's next_after.")][FromQuery(Name = "after")] int? after,
        [Description("The most lines to return: 1 to 1000, default 500.")][FromQuery(Name = "limit")] int? limit,
        [Description("Seconds to wait for new lines while the build runs: 0 to 25, default 0.")][FromQuery(Name = "wait")] int? wait,
        FunctionsDbContext db,
        ITenantContext tenant,
        BuildLogSignals<BuildId> signals,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        var from = after ?? 0;
        var count = limit ?? DefaultLogLimit;
        var seconds = wait ?? 0;
        if (from < 0)
        {
            errors.Add(new FieldError("query", "after", "out_of_range", "after is 0 or more."));
        }

        if (count is < 1 or > MaxLogLimit)
        {
            errors.Add(new FieldError("query", "limit", "out_of_range", $"limit is 1 to {MaxLogLimit}."));
        }

        if (seconds is < 0 or > MaxWaitSeconds)
        {
            errors.Add(new FieldError("query", "wait", "out_of_range", $"wait is 0 to {MaxWaitSeconds} seconds."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        BuildId buildId;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            var (_, row, problem) = await FindAsync(connection, raw, projectId, name, build, "", cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (problem is not null)
            {
                return problem;
            }

            buildId = row!.Id;
        }

        var deadline = time.GetUtcNow() + TimeSpan.FromSeconds(seconds);
        var waiting = seconds > 0 && signals.TryEnter(projectId, options.Value.Builds.MaxLogWaitersPerProject);
        try
        {
            while (true)
            {
                var pulse = waiting ? signals.Watch(buildId) : null;
                try
                {
                    var page = await ReadPageAsync(db, projectId, buildId, from, count, cancellationToken).ConfigureAwait(false);
                    var left = deadline - time.GetUtcNow();
                    if (page is null)
                    {
                        return BuildNotFound(build);
                    }

                    if (!waiting || page.Lines.Count > 0 || page.Done || left <= TimeSpan.Zero)
                    {
                        return TypedResults.Ok(page);
                    }

                    // Hold no connection or transaction while waiting: a pulse after a batch, or a database check each second.
                    var nap = left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1);
                    await Task.WhenAny(pulse!, Task.Delay(nap, time, cancellationToken)).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally
                {
                    if (pulse is not null)
                    {
                        signals.Unwatch(buildId);
                    }
                }
            }
        }
        finally
        {
            if (waiting)
            {
                signals.Leave(projectId);
            }
        }
    }

    /// <summary>One page of lines and the build's state, read in one snapshot; null when the build is gone.</summary>
    private static async Task<FunctionBuildLogPage?> ReadPageAsync(FunctionsDbContext db, ProjectId projectId, BuildId buildId, int after, int limit,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var build = await BuildStore.FindAsync(connection, raw, projectId, buildId, null, cancellationToken).ConfigureAwait(false);
        if (build is null)
        {
            return null;
        }

        var lines = new List<FunctionBuildLogLine>();
        var bytes = 0;
        await using (var command = FunctionsSql.Command(
            "SELECT seq, stream, text, at FROM functions.build_logs WHERE build_id = $1 AND project_id = $2 AND seq > $3 ORDER BY seq LIMIT $4",
            connection, raw, FunctionsSql.Uuid(buildId.Value), FunctionsSql.Uuid(projectId.Value), FunctionsSql.Int(after), FunctionsSql.Int(limit)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var text = reader.GetString(2);
                var size = Encoding.UTF8.GetByteCount(text);
                if (lines.Count > 0 && bytes + size > MaxLogPageBytes)
                {
                    break;
                }

                bytes += size;
                lines.Add(new FunctionBuildLogLine(reader.GetInt32(0), (FunctionBuildLogSource)reader.GetInt16(1), text, reader.GetFieldValue<DateTimeOffset>(3)));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var next = lines.Count > 0 ? lines[^1].Seq : after;
        return new FunctionBuildLogPage(lines, next, !build.IsActive && build.LogLines <= next, build.LogTruncated);
    }

    private static async Task<Results<Ok<FunctionBuild>, ProblemResult>> CancelAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "build")] string build,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IJobQueue queue,
        IDryRunContext dryRun,
        SourceFiles sources,
        BuildLogSignals<BuildId> signals,
        FunctionsMetrics metrics,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var (function, row, problem) = await FindAsync(connection, raw, projectId, name, build, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        if (!row!.IsActive)
        {
            return FunctionsErrors.BuildFinished.Problem($"The build {row.Id} already ended {row.Status}.");
        }

        var before = row.Status;
        await BuildStore.FinishAsync(connection, raw, row.Id, before, BuildStatus.Canceled, null, null, null, null, now, cancellationToken).ConfigureAwait(false);
        var canceled = await BuildLogs.AppendAsync(connection, raw, row, [new PendingLine(FunctionBuildLogSource.System, "build canceled")],
            options.Value.Builds.MaxLogBytes, now, cancellationToken).ConfigureAwait(false);
        canceled = canceled with { Status = BuildStatus.Canceled, FinishedAt = now };
        await queue.EnqueueAsync(connection, raw, FunctionsJobs.DeleteImages, new DeleteImages(projectId, [row.Id]),
            new EnqueueOptions { OrganizationId = tenant.OrganizationId, ProjectId = projectId, RunAt = now + FunctionsJobs.ImageRemovalDelay },
            cancellationToken).ConfigureAwait(false);
        await BuildStore.WriteEventAsync(outbox, audit, connection, raw, FunctionBuildChanged.Canceled, tenant.OrganizationId, canceled, function!.Name, before, now,
            cancellationToken).ConfigureAwait(false);
        if (dryRun.Active)
        {
            dryRun.RecordFile(sources.PathOf(projectId, row.Id), "delete");
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            signals.Pulse(row.Id);
            sources.Delete(projectId, row.Id);
            metrics.BuildEnded(canceled.Runtime, canceled.Status, null, canceled.DurationMs);
        }

        return TypedResults.Ok(canceled.ToWire(function.Name));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "build")] string build,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IJobQueue queue,
        IDryRunContext dryRun,
        SourceFiles sources,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);

        // The function row lock first, as every deployment change and the build job take it (spec 0060, AC-6): a
        // deployment made from this build while we waited is then seen by the read below, never missed.
        var (function, row, problem) = await FindAsync(connection, raw, projectId, name, build, "FOR UPDATE", cancellationToken, functionLock: "FOR UPDATE")
            .ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        if (row!.IsActive)
        {
            return FunctionsErrors.BuildActive.Problem($"The build {row.Id} is still {row.Status}. Cancel it first.");
        }

        if (row.DeploymentId is { } deployment)
        {
            return FunctionsErrors.BuildDeployed.Problem($"The build {row.Id} has the deployment {deployment}.",
                $"Delete the deployment {deployment} instead: that deletes its build too. An active deployment must be replaced first.");
        }

        await using (var delete = FunctionsSql.Command("""
            DELETE FROM functions.builds b WHERE b.id = $1 AND NOT EXISTS (SELECT 1 FROM functions.deployments d WHERE d.build_id = b.id)
            """, connection, raw, FunctionsSql.Uuid(row.Id.Value)))
        {
            // Nothing deleted means a deployment holds the build after all: refuse, and touch no image, source or event.
            if (await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return FunctionsErrors.BuildDeployed.Problem($"The build {row.Id} has a deployment.",
                    "Delete its deployment instead: that deletes its build too. An active deployment must be replaced first.");
            }
        }

        await queue.EnqueueAsync(connection, raw, FunctionsJobs.DeleteImages, new DeleteImages(projectId, [row.Id]),
            new EnqueueOptions { OrganizationId = tenant.OrganizationId, ProjectId = projectId, RunAt = now + FunctionsJobs.ImageRemovalDelay },
            cancellationToken).ConfigureAwait(false);
        await BuildStore.WriteEventAsync(outbox, audit, connection, raw, FunctionBuildChanged.Deleted, tenant.OrganizationId, row, function!.Name, row.Status, now,
            cancellationToken).ConfigureAwait(false);
        if (dryRun.Active)
        {
            dryRun.RecordFile(sources.PathOf(projectId, row.Id), "delete");
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            sources.Delete(projectId, row.Id);
        }

        return ApiResults.NoContent();
    }

    /// <summary>The function and its build, or the problem that answers: a build is found only through its function.</summary>
    private static async Task<(FunctionRow? Function, BuildRow? Build, ProblemResult? Problem)> FindAsync(NpgsqlConnection connection, NpgsqlTransaction raw,
        ProjectId projectId, string name, string build, string lockClause, CancellationToken cancellationToken, string functionLock = "")
    {
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, functionLock).ConfigureAwait(false);
        if (function is null)
        {
            return (null, null, FunctionEndpoints.NotFound(name));
        }

        if (!BuildId.TryParse(build, null, out var buildId))
        {
            return (function, null, BuildNotFound(build));
        }

        var row = await BuildStore.FindAsync(connection, raw, projectId, buildId, function.Id, cancellationToken, lockClause).ConfigureAwait(false);
        return row is null ? (function, null, BuildNotFound(build)) : (function, row, null);
    }
}

/// <summary>The services <see cref="BuildEndpoints.QueueBuildAsync"/> writes through.</summary>
internal sealed record BuildQueue(
    FunctionsDbContext Db,
    ITenantContext Tenant,
    IProjectDirectory Projects,
    IOutboxWriter Outbox,
    IAuditWriter Audit,
    IJobQueue Queue,
    IDryRunContext DryRun,
    SourceFiles Sources,
    RuntimeImages Images,
    IOptions<FunctionsOptions> Options,
    TimeProvider Time);
