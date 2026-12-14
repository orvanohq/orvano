using System.ComponentModel;
using System.Data;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Builds;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Errors;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Builds;

/// <summary>
/// <c>site_deployment.logs</c> (spec 0082, AC-7): a deployment's build log after a sequence number, with the long poll of
/// <c>function_build.logs</c> (spec 0055, AC-8). A <c>static</c> deployment answers an empty, done page.
/// </summary>
internal static class BuildLogEndpoint
{
    public const int MaxLogLimit = 1000;

    public const int DefaultLogLimit = 500;

    public const int MaxWaitSeconds = 25;

    public const int MaxLogPageBytes = 1024 * 1024;

    public static async Task<Results<Ok<FunctionBuildLogPage>, ProblemResult>> LogsAsync(
        [FromRoute(Name = "site")] string name,
        [FromRoute(Name = "deployment")] SiteDeploymentId id,
        [Description("Return lines after this sequence number (0 or more, default 0): pass the last answer's next_after.")][FromQuery(Name = "after")] int? after,
        [Description("The most lines to return: 1 to 1000, default 500.")][FromQuery(Name = "limit")] int? limit,
        [Description("Seconds to wait for new lines while the build runs: 0 to 25, default 0.")][FromQuery(Name = "wait")] int? wait,
        SitesDbContext db,
        ITenantContext tenant,
        BuildLogSignals<SiteDeploymentId> signals,
        IOptions<SitesOptions> options,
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

        var projectId = SitesSql.ProjectOf(tenant);
        SiteId siteId;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (site is null)
            {
                return SiteEndpoints.NotFound(name);
            }

            siteId = site.Id;
        }

        var deadline = time.GetUtcNow() + TimeSpan.FromSeconds(seconds);
        var waiting = seconds > 0 && signals.TryEnter(projectId, options.Value.Builds.MaxLogWaitersPerProject);
        try
        {
            while (true)
            {
                var pulse = waiting ? signals.Watch(id) : null;
                try
                {
                    var page = await ReadPageAsync(db, projectId, siteId, id, from, count, cancellationToken).ConfigureAwait(false);
                    var left = deadline - time.GetUtcNow();
                    if (page is null)
                    {
                        return DeploymentEndpoints.DeploymentNotFound(id.ToString());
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
                        signals.Unwatch(id);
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

    private static async Task<FunctionBuildLogPage?> ReadPageAsync(SitesDbContext db, ProjectId projectId, SiteId siteId, SiteDeploymentId id, int after,
        int limit, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var deployment = await DeploymentStore.FindAsync(connection, raw, siteId, id, cancellationToken).ConfigureAwait(false);
        if (deployment is null)
        {
            return null;
        }

        var lines = new List<FunctionBuildLogLine>();
        var bytes = 0;
        foreach (var line in await SiteBuildLogs.ReadAsync(connection, raw, projectId, id, after, limit, cancellationToken).ConfigureAwait(false))
        {
            var size = Encoding.UTF8.GetByteCount(line.Text);
            if (lines.Count > 0 && bytes + size > MaxLogPageBytes)
            {
                break;
            }

            bytes += size;
            lines.Add(line);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var next = lines.Count > 0 ? lines[^1].Seq : after;
        return new FunctionBuildLogPage(lines, next, !deployment.IsActive && deployment.LogLines <= next, deployment.LogTruncated);
    }
}
