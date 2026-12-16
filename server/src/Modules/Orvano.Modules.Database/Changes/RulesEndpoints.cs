using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Database.Databases;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Changes;

/// <summary>The body of <c>table.plan_rules</c>: each list null or left out keeps that action's rule.</summary>
internal sealed class PlanRulesRequest
{
    /// <summary>Who may read rows: principals such as <c>any</c>, <c>guests</c>, <c>users</c>, <c>owner</c>, <c>user:usr_…</c> or <c>label:&lt;label&gt;</c>, at most 50. Null keeps the rule; an empty list allows nobody.</summary>
    public IReadOnlyList<string>? Read { get; init; }

    /// <summary>Who may create rows. Null keeps the rule.</summary>
    public IReadOnlyList<string>? Create { get; init; }

    /// <summary>Who may update rows; they must also be allowed to read them. Null keeps the rule.</summary>
    public IReadOnlyList<string>? Update { get; init; }

    /// <summary>Who may delete rows; they must also be allowed to read them. Null keeps the rule.</summary>
    public IReadOnlyList<string>? Delete { get; init; }

    /// <summary>A note for people, 1 to 200 characters.</summary>
    public string? Description { get; init; }
}

/// <summary>
/// <c>POST /v1/db/{database}/tables/{table}/rules</c> (spec 0035, AC-12; spec 0094 names the database): plans exactly the migration <c>migration.plan</c> would plan
/// for one <c>set_rules</c> operation. Nothing is applied.
/// </summary>
internal static class RulesEndpoints
{
    // Spec 0035: the MCP tool's description, written for a model.
    private const string SetTablePermissionsTool = """
        Plan new permission rules for one table. This only plans: it answers a migration (mig_...) holding one set_rules operation, with warnings such as exposes (the rule opens rows to the public) and breaking (callers lose access). Read them, then call apply_migration with the id. Send any of read, create, update and delete, each a list of principals: any (everyone), guests (callers with no user), users (any signed in user), owner (the user in the row's owner_id), user:usr_... (one user) or label:<label> (users with that label). Left out keeps that rule; an empty list allows nobody. update and delete also need read. Applying rule changes needs a token with admin; otherwise a person applies the plan.
        """;

    public static void Map(RouteGroupBuilder db)
    {
        db.MapPost("/tables/{table}/rules", PlanAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.DatabaseWrite)
            .WithName("table.plan_rules")
            .WithSummary("Plan new permission rules for one table: a migration with one set_rules operation. Apply it with migration.apply.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.MigrationInvalid, DatabaseErrors.LimitReached,
                AccessErrors.CsrfFailed)
            .McpTool("set_table_permissions", "Plan table permissions", SetTablePermissionsTool);
    }

    private static async Task<Results<Created<MigrationBody>, ProblemResult>> PlanAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        [FromRoute(Name = "table")] string table,
        PlanRulesRequest request,
        DatabaseDirectory databases,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        DatabaseMetrics metrics,
        IOptions<DatabaseModuleOptions> options,
        TimeProvider time,
        ILogger<MigrationEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Read is null && request.Create is null && request.Update is null && request.Delete is null)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "read", "required", "Send at least one of read, create, update or delete."));
        }

        var target = await databases.ResolveAsync(
            tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs."), databaseName, cancellationToken).ConfigureAwait(false);
        var operation = new MigrationOperation
        {
            Type = OperationTypes.SetRules,
            Table = table,
            Rules = new TableRulesChange { Read = request.Read, Create = request.Create, Update = request.Update, Delete = request.Delete },
        };
        return await MigrationEndpoints.PlanOperationsAsync(target, request.Description, [operation], RenameFields, tenant, dataSource, null, projects, outbox, audit, committer,
            dryRun, metrics, options, time, logger, cancellationToken).ConfigureAwait(false);
    }

    // The core names fields for migration.plan's body (operations[0].rules.read); this body names them read, and the table is the path.
    private static IReadOnlyList<FieldError> RenameFields(IReadOnlyList<FieldError> errors) =>
        [.. errors.Select(error => error.Field switch
        {
            var field when field.StartsWith("operations[0].rules.", StringComparison.Ordinal) => error with { Field = field["operations[0].rules.".Length..] },
            "operations[0].table" => error with { In = "path", Field = "table" },
            var field when field.StartsWith("operations[0].", StringComparison.Ordinal) => error with { Field = field["operations[0].".Length..] },
            _ => error,
        })];
}
