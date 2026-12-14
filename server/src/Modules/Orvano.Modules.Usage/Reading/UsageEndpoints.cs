using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Modules.Usage.Persistence;

namespace Orvano.Modules.Usage.Reading;

/// <summary>
/// <c>project_usage.get</c>, <c>GET /v1/usage</c>, and <c>project_usage.list</c>, <c>GET /v1/usage/projects</c>
/// (spec 0084, AC-6 to AC-8): members, viewer and up; the first also for agents, as the MCP tool <c>get_project_usage</c>.
/// Reading writes nothing.
/// </summary>
internal static class UsageEndpoints
{
    private const string Tool = """
        Read this project's usage and health. Answers, for the window (24h, the default, or 7d): requests to the project's client and server endpoints and its functions, errors (answers with status 500 or more), function runs and failed runs, each hour of the window, the project's users (total, and active in the window) and storage (bytes and files) as of measured_at, and health: healthy, or attention with its issues (failing_webhooks, failing_domains, error_rate over the last two hours). Counts are approximate and may lag by about a minute; users and storage by up to 5 minutes. To see the errors themselves, use get_logs with level error.
        """;

    public static void Map(RouteGroupBuilder usage)
    {
        usage.MapGet("", GetAsync)
            .RequiresProject()
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents()
            .WithQueryParameters<UsageWindow, RouteHandlerBuilder>(
                [new(UsageWindow.Name, "The window: 24h (the default) or 7d.", Values: UsageWindow.Values)])
            .WithName("project_usage.get")
            .WithSummary("Get the project's usage and health: requests, errors and function runs hour by hour for the last 24 hours or 7 days, users, storage and health.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("get_project_usage", "Read the project's usage and health", Tool);

        usage.MapGet("/projects", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithQueryParameters<UsageProjectIds, RouteHandlerBuilder>(
                [new(UsageProjectIds.Name, "1 to 100 project IDs (prj_...), comma separated, with no spaces.", Pattern: ProjectIdsPattern, Required: true)])
            .WithName("project_usage.list")
            .WithSummary("List the usage of several projects in short for the last 24 hours: requests, errors, users, storage and health.");
    }

    private const string ProjectIdsPattern = "^prj_[0-9a-hjkmnp-tv-z]{26}(,prj_[0-9a-hjkmnp-tv-z]{26}){0,99}$";

    private static async Task<Ok<ProjectUsage>> GetAsync(
        UsageWindow window,
        ITenantContext tenant,
        UsageStore store,
        IOptions<UsageOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");
        var now = time.GetUtcNow();
        var current = UsageSql.HourOf(now);
        var since = current.AddHours(1 - window.Hours);
        var rows = await store.ReadAsync(projectId, since, current, cancellationToken).ConfigureAwait(false);

        var hours = new List<UsageHour>(window.Hours);
        long requests = 0, errors = 0, runs = 0, failures = 0;
        for (var at = since; at <= current; at = at.AddHours(1))
        {
            var counts = rows.Hours.GetValueOrDefault(at);
            hours.Add(new UsageHour(at, counts.Requests, counts.Errors, counts.FunctionRuns, counts.FunctionFailures));
            (requests, errors, runs, failures) = (requests + counts.Requests, errors + counts.Errors, runs + counts.FunctionRuns, failures + counts.FunctionFailures);
        }

        var gauge = rows.Gauge;
        var health = Health(rows, current, options.Value.Health);
        var users = gauge is null ? null : new UsageUsers(gauge.UsersTotal, window.Hours == 24 ? gauge.UsersActive24h : gauge.UsersActive7d);
        var storage = gauge is null ? null : new UsageStorage(gauge.StorageBytes, gauge.StorageFiles);
        return TypedResults.Ok(new ProjectUsage(window.Value, since, now, requests, errors, runs, failures, hours, users, storage, health, gauge?.MeasuredAt));
    }

    private static async Task<Ok<ProjectUsageList>> ListAsync(
        UsageProjectIds projectIds,
        IProjectDirectory projects,
        UsageStore store,
        IOptions<UsageOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var existing = (await projects.ListAsync(cancellationToken).ConfigureAwait(false)).Select(p => p.Id).ToHashSet();
        var listed = projectIds.Ids.Where(existing.Contains).ToList();
        var current = UsageSql.HourOf(time.GetUtcNow());
        var since = current.AddHours(-23);
        var all = await store.ReadManyAsync(listed, since, current, cancellationToken).ConfigureAwait(false);
        var data = new List<ProjectUsageSummary>(listed.Count);
        for (var i = 0; i < listed.Count; i++)
        {
            var rows = all[i];
            var (requests, errors) = rows.Hours.Values.Aggregate((0L, 0L), (sum, c) => (sum.Item1 + c.Requests, sum.Item2 + c.Errors));
            data.Add(new ProjectUsageSummary(listed[i], requests, errors, rows.Gauge?.UsersTotal, rows.Gauge?.StorageBytes,
                Health(rows, current, options.Value.Health), rows.Gauge?.MeasuredAt));
        }

        return TypedResults.Ok(new ProjectUsageList(data));
    }

    // AC-8: the error rate reads the current and the previous hour bucket.
    private static ProjectHealth Health(UsageRows rows, DateTimeOffset current, UsageHealthOptions options)
    {
        var now = rows.Hours.GetValueOrDefault(current);
        var before = rows.Hours.GetValueOrDefault(current.AddHours(-1));
        return HealthRule.Evaluate(rows.Gauge, now.Requests + before.Requests, now.Errors + before.Errors, options);
    }
}
