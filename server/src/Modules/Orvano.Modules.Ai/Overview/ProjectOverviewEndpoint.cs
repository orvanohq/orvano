using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.Overview;

/// <summary>The project an overview is about.</summary>
/// <param name="Id">The project ID.</param>
/// <param name="Name">The project name.</param>
internal sealed record OverviewProject(ProjectId Id, string Name);

/// <summary>Who is calling: an agent token or a person.</summary>
/// <param name="Type"><c>agent</c> or <c>account</c>.</param>
/// <param name="Id">The token's <c>agt_</c> ID or the account's <c>acc_</c> ID.</param>
/// <param name="Name">The token's or the account's name.</param>
/// <param name="Role">The role that applies now: an agent's issuer's live role, or the person's own.</param>
/// <param name="Scopes">An agent's scopes; null for a person.</param>
/// <param name="DryRunOnly">Whether an agent may only dry run changes; null for a person.</param>
/// <param name="ExpiresAt">When an agent token stops working; null for a person.</param>
internal sealed record OverviewCaller(string Type, string Id, string? Name, string? Role, IReadOnlyList<string>? Scopes, bool? DryRunOnly, DateTimeOffset? ExpiresAt);

/// <summary>Where to reach this Orvano.</summary>
/// <param name="Api">The API root, ending in <c>/v1</c>.</param>
/// <param name="Mcp">The MCP endpoint, or null when it is turned off.</param>
/// <param name="Console">The project's page in the console.</param>
internal sealed record OverviewUrls(string Api, string? Mcp, string Console);

/// <summary>Who may do what with a table's rows under rules: principals such as <c>guests</c> or <c>owner</c>; empty allows nobody.</summary>
/// <param name="Read">Who may read rows.</param>
/// <param name="Create">Who may create rows.</param>
/// <param name="Update">Who may update rows.</param>
/// <param name="Delete">Who may delete rows.</param>
internal sealed record OverviewRules(IReadOnlyList<string> Read, IReadOnlyList<string> Create, IReadOnlyList<string> Update, IReadOnlyList<string> Delete);

/// <summary>One table in short.</summary>
/// <param name="Name">The table name.</param>
/// <param name="Columns">Its column names, system columns first.</param>
/// <param name="Rules">Its permission rules.</param>
internal sealed record OverviewTable(string Name, IReadOnlyList<string> Columns, OverviewRules Rules);

/// <summary>One database of the project in short (spec 0094).</summary>
/// <param name="Name">The database's name, <c>default</c> for the project's own.</param>
/// <param name="Type">Its type, <c>postgres</c>.</param>
/// <param name="Version">Its schema version, 0 before the first migration.</param>
/// <param name="UpdatedAt">When its last migration applied, or null.</param>
/// <param name="Tables">Its tables.</param>
internal sealed record OverviewDatabase(string Name, string Type, int Version, DateTimeOffset? UpdatedAt, IReadOnlyList<OverviewTable> Tables);

/// <summary>
/// The answer of <c>project.get_overview</c> (spec 0035, AC-11): the project, the caller, the URLs, every database in short
/// (spec 0094; null for an agent without <c>database.read</c>) and next step hints.
/// </summary>
/// <param name="Project">The project.</param>
/// <param name="Caller">The caller.</param>
/// <param name="Urls">The URLs.</param>
/// <param name="Databases">Every database, <c>default</c> first, or null when the caller may not read them.</param>
/// <param name="NextSteps">Short hints on what to do next.</param>
internal sealed record ProjectOverviewBody(OverviewProject Project, OverviewCaller Caller, OverviewUrls Urls, IReadOnlyList<OverviewDatabase>? Databases, IReadOnlyList<string> NextSteps);

/// <summary><c>GET /v1/project/overview</c> (spec 0035, AC-11), the MCP tool <c>get_project_overview</c>.</summary>
internal static class ProjectOverviewEndpoint
{
    // Spec 0035: the MCP tool's description, written for a model.
    private const string OverviewTool = """
        Start here. Answers the project you work in, who you are (your token's name, scopes, whether it may only dry run, when it expires, and your issuer's role), the API, MCP and console URLs, every database (default first) with its tables, their columns and permission rules (when your token may read the database), and next steps. Call it first, and again when you are unsure what you may do.
        """;

    public static void Map(RouteGroupBuilder project)
    {
        project.MapGet("/overview", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents()
            .WithName("project.get_overview")
            .WithSummary("Get an overview of the project for an agent or a person: the project, the caller, the URLs, every database and its tables in short, and next steps.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("get_project_overview", "Project overview", OverviewTool);
    }

    private static async Task<Results<Ok<ProjectOverviewBody>, ProblemResult>> GetAsync(
        HttpContext context,
        ITenantContext tenant,
        IProjectDirectory projects,
        ISchemaOverview schemas,
        PublicUrl publicUrl,
        IOptionsMonitor<AiOptions> options,
        CancellationToken cancellationToken)
    {
        var projectId = tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");
        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        var actor = tenant.Actor ?? throw new InvalidOperationException("Authorize sets a caller before the handler runs.");
        var agent = context.AgentCallerOf();
        var scopes = agent is null ? null : context.CallerScopesOf()?.Order(StringComparer.Ordinal).ToList() ?? [];
        var role = context.CallerRoleOf()?.ToName();
        var caller = agent is not null
            ? new OverviewCaller("agent", agent.Id.ToString(), actor.Name, role, scopes, agent.DryRunOnly, agent.ExpiresAt)
            : new OverviewCaller("account", actor.Id is { } id ? AccountId.From(id).ToString() : "", actor.Name, role, null, null, null);

        // admin alone does not count: an agent must hold database.read itself (spec 0035, AC-6).
        List<OverviewDatabase>? databases = null;
        if (agent is null || scopes!.Contains(ApiScopes.DatabaseRead))
        {
            var summaries = await schemas.GetAsync(projectId, cancellationToken).ConfigureAwait(false);
            databases = [.. summaries.Select(summary => new OverviewDatabase(summary.Name, summary.Type, summary.Version, summary.UpdatedAt, [.. summary.Tables.Select(t =>
                new OverviewTable(t.Name, t.Columns, new OverviewRules(t.Read, t.Create, t.Update, t.Delete)))]))];
        }

        var origin = publicUrl.Origin;
        var urls = new OverviewUrls(origin + ApiPaths.V1, options.CurrentValue.Mcp.Enabled ? origin + ApiPaths.Mcp : null,
            publicUrl.Console($"/console/project/overview/?project={projectId}"));
        return TypedResults.Ok(new ProjectOverviewBody(new OverviewProject(project.Id, project.Name), caller, urls, databases,
            OverviewHints.For(databases, agent, scopes)));
    }
}

/// <summary>The <c>next_steps</c> of the overview (spec 0035, "Overview hints"), in this order, each when its condition holds.</summary>
internal static class OverviewHints
{
    public const string NoTables = "Create your first table with plan_migration (operation create_table), then apply_migration.";
    public const string ReadTables = "Call describe_schema for column types, then query_rows to read rows.";
    public const string Guest = "You read and write rows under each table's permission rules, as a guest. A table with no rules is closed to you; a person applies rule changes, or plan them with set_table_permissions.";
    public const string DryRunOnly = "This token is dry run only: pass dry_run: true to every tool that changes something.";
    public const string CannotWrite = "This token cannot change tables or rows.";
    public const string ExplainErrors = "When a call fails, call explain_error with its request ID.";

    public static IReadOnlyList<string> For(IReadOnlyList<OverviewDatabase>? databases, AgentCaller? agent, IReadOnlyList<string>? scopes)
    {
        var steps = new List<string>();
        var tables = databases?.Sum(d => d.Tables.Count);
        if (tables == 0)
        {
            steps.Add(NoTables);
        }

        if (tables > 0)
        {
            steps.Add(ReadTables);
        }

        if (agent is not null && scopes?.Contains(AgentScopes.Admin) != true)
        {
            steps.Add(Guest);
        }

        if (agent?.DryRunOnly == true)
        {
            steps.Add(DryRunOnly);
        }

        if (agent is not null && scopes?.Contains(ApiScopes.DatabaseWrite) != true)
        {
            steps.Add(CannotWrite);
        }

        if (agent is not null && scopes?.Contains(ApiScopes.LogsRead) == true)
        {
            steps.Add(ExplainErrors);
        }

        return steps;
    }
}
