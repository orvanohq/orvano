using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Databases;

/// <summary>
/// The <c>confirm</c> query parameter of a database delete (spec 0094, AC-7): the database's name again, so a delete
/// never happens by a slip. It binds itself, so a missing one reaches the handler's own <c>422</c>.
/// </summary>
internal sealed class DeleteConfirmation
{
    public const string Name = "confirm";

    public string? Value { get; private init; }

    public static ValueTask<DeleteConfirmation?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        ArgumentNullException.ThrowIfNull(context);
        var value = context.Request.Query.TryGetValue(Name, out var values) && values.Count == 1 ? values[0] : null;
        return ValueTask.FromResult<DeleteConfirmation?>(new DeleteConfirmation { Value = value });
    }
}

/// <summary>What an agent's database delete request hands the approval queue (spec 0094, AC-8), from the database as read now.</summary>
internal static class DatabaseDeleteRequests
{
    public static ApprovalRequest RequestFor(DatabaseRecord database, StoredSchema schema, string? reason, ApprovalAgent agent, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(agent);
        var tables = schema.Document.Tables.Select(t => t.Name).Order(StringComparer.Ordinal).ToList();
        List<string> warnings = [];
        if (tables.Count > 0)
        {
            warnings.Add("Every row in its tables is removed for good; only a backup brings them back.");
        }

        var count = tables.Count;
        var lines = new[]
        {
            $"Delete database {database.Name} ({database.Id})",
            string.Create(CultureInfo.InvariantCulture, $"Its {count} {(count == 1 ? "table" : "tables")}, their rows, migrations and SQL console login are removed for good."),
        };
        var preview = new ApprovalPreview(lines, Destructive: true, ChangesRules: false, [$"database {database.Name}", .. tables.Select(t => $"table {database.Name}.{t}")], warnings);
        return new ApprovalRequest(ApprovalKinds.DatabaseDelete, database.Id.Value, database.Id.ToString(), $"Delete database {database.Name}", reason, preview,
            DatabaseDeletion.Digest(database.Id, database.Name, schema.Version), now + ApprovalLifetimes.Delete, agent);
    }
}

/// <summary>Spec 0094, AC-7 to AC-9: the delete twins and the agent's request.</summary>
internal static partial class DatabaseEndpoints
{
    private const string RequestDeleteTool = """
        Ask a person to delete a database with every table and row in it, its migrations and its SQL console, for good. Nothing is deleted now: the answer is pending_approval (its id, status and expires_at), and a member approves or rejects it in the console within 24 hours. Inputs: database (its name; default can never be deleted) and reason (optional, at most 500 characters, shown to the person). If its schema changes before they approve, the request is voided and you ask again. Poll list_pending_approvals to see the decision. Asking twice for the same database answers the same approval. Try it with dry_run: true.
        """;

    private static readonly ErrorDefinition[] DeleteErrors =
    [
        ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.DatabaseProtected,
        DatabaseErrors.DatabaseBusy, DatabaseErrors.ApplyInProgress, DatabaseErrors.ConfirmationRequired,
    ];

    private static readonly QueryParameter ConfirmParameter =
        new(DeleteConfirmation.Name, "The database's name again, so a delete never happens by a slip.", MaxLength: 32, Required: true);

    private static void MapServerDelete(RouteGroupBuilder databases) =>
        databases.MapDelete("/{database}", DeleteAsync)
            .RequiresScope(ApiScopes.DatabaseWrite)
            .WithQueryParameters<DeleteConfirmation, RouteHandlerBuilder>([ConfirmParameter])
            .WithName("database.delete")
            .WithSummary("Delete a database with every table and row in it, its migrations and its SQL console login, for good. confirm must repeat its name; default is never deleted.")
            .WithErrors([.. DeleteErrors, AccessErrors.AgentApprovalRequired]);

    private static void MapManagementDelete(RouteGroupBuilder databases)
    {
        databases.MapDelete("/{database}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithQueryParameters<DeleteConfirmation, RouteHandlerBuilder>([ConfirmParameter])
            .WithName("project_database.delete")
            .WithSummary("Delete a database with every table and row in it, its migrations and its SQL console login, for good. confirm must repeat its name; default is never deleted.")
            .WithErrors([.. DeleteErrors, AccessErrors.CsrfFailed]);

        databases.MapPost("/{database}/request_delete", RequestDeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.DatabaseWrite)
            .WithName("project_database.request_delete")
            .WithSummary("As an agent, ask a person to delete a database with every table and row in it. Nothing is deleted until a member approves it in the console.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.DatabaseProtected,
                PlatformErrors.AuthForbidden, ApprovalErrors.LimitReached, AccessErrors.CsrfFailed)
            .McpTool("request_database_delete", "Ask to delete a database", RequestDeleteTool, destructive: false);
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DeleteConfirmation confirmation,
        ITenantContext tenant,
        DatabaseSchemas schemas,
        DatabaseDeletion deletion,
        IProjectDirectory projects,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        ILogger<DatabaseEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmation);

        // AC-8: an agent token reaches server routes by scope, so the server twin refuses it here; it asks with request_delete.
        if (tenant.Actor.Type == ActorType.Agent)
        {
            return AccessErrors.AgentApprovalRequired.Problem(
                "An agent never deletes a database itself.",
                "Call request_database_delete (POST /v1/db/databases/{database}/request_delete) with a reason; a person approves it in the console.");
        }

        if (databaseName == DatabaseNames.Default)
        {
            return Protected();
        }

        if (!DatabaseNames.IsName(databaseName) || DatabaseNames.IsReserved(databaseName))
        {
            return NotFound(databaseName);
        }

        if (confirmation.Value != databaseName)
        {
            return DatabaseErrors.ConfirmationRequired.Problem(
                $"Deleting {databaseName} removes every table and row in it for good, so confirm must repeat its name.",
                $"Send the request again with confirm={databaseName}.");
        }

        var (projectId, organizationId) = TenantOf(tenant);
        await using var connection = await schemas.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        var outcome = await deletion.DeleteAsync(connection, transaction, projectId, organizationId, databaseName, null, cancellationToken).ConfigureAwait(false);
        if (outcome.Deleted is not { } deleted)
        {
            return outcome.Refusal!;
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            LogDeleted(logger, deleted.Id, projectId);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<DeleteRequestAnswer>, ProblemResult>> RequestDeleteAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DeleteApprovalRequest request,
        ITenantContext tenant,
        IApprovalRequests approvals,
        Npgsql.NpgsqlDataSource dataSource,
        HttpContext http,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Spec 0067, AC-10: the body first, for any caller, as the migration apply does.
        var (reason, reasonError) = ApprovalText.Check(request.Reason, "reason");
        if (reasonError is not null)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "reason", "invalid", reasonError));
        }

        if (tenant.Actor.Type != ActorType.Agent)
        {
            return PlatformErrors.AuthForbidden.Problem("Only an agent asks for a delete. Delete it directly, with confirm set to its name.");
        }

        if (databaseName == DatabaseNames.Default)
        {
            return Protected();
        }

        if (!DatabaseNames.IsName(databaseName) || DatabaseNames.IsReserved(databaseName))
        {
            return NotFound(databaseName);
        }

        var projectId = ProjectOf(tenant);
        ApprovalRequest asked;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            var record = await DatabaseStore.FindAsync(connection, transaction, projectId, databaseName, forUpdate: false, cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                return NotFound(databaseName);
            }

            var schema = await SchemaStore.ReadAsync(connection, transaction, projectId, record.Id, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            asked = DatabaseDeleteRequests.RequestFor(record, schema, reason, ApprovalAgents.From(http, tenant), time.GetUtcNow());
        }

        var ticket = await approvals.RequestAsync(asked, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new DeleteRequestAnswer(new PendingApprovalBody(ticket.Id, ticket.Status, ticket.ExpiresAt)));
    }

    private static ProblemResult Protected() =>
        DatabaseErrors.DatabaseProtected.Problem("default is the database every project keeps for as long as the project exists.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted database {DatabaseId} in project {ProjectId}")]
    private static partial void LogDeleted(ILogger logger, DatabaseId databaseId, ProjectId projectId);
}
