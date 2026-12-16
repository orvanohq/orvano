using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Schema;

/// <summary>A database's schema: every table with its columns and indexes.</summary>
/// <param name="Version">The schema version: 0 before any migration, plus 1 per applied migration.</param>
/// <param name="UpdatedAt">When the last migration was applied, or <see langword="null"/> at version 0.</param>
/// <param name="Tables">The tables, by name. Each starts with its system columns id, created_at, updated_at and owner_id.</param>
internal sealed record SchemaBody(int Version, DateTimeOffset? UpdatedAt, IReadOnlyList<TableModel> Tables);

/// <summary>
/// <c>/v1/db/{database}/schema</c> and <c>/v1/db/{database}/tables/{table}</c> (spec 0028, AC-14; spec 0094 names the
/// database), for any member of the project.
/// </summary>
internal static class SchemaEndpoints
{
    // Spec 0035: the MCP tool's description, written for a model.
    private const string DescribeSchemaTool = """
        Read one database's schema (database is its name; every project has default): its version and every table with its columns (name, type, required, unique, default, enum values, relation target), its indexes and its permission rules (who may read, create, update and delete rows). Every table has the system columns id, created_at, updated_at and owner_id. Call this before you plan a migration or query rows, so you use real table and column names. To change the schema, call plan_migration and then apply_migration.
        """;

    public static void MapSchema(RouteGroupBuilder db)
    {
        db.MapGet("/schema", GetSchemaAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("schema.get")
            .WithSummary("Get a database's schema: its version and every table with its columns and indexes.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound)
            .McpTool("describe_schema", "Describe the schema", DescribeSchemaTool);

        db.MapGet("/schema/stats", GetStatsAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("schema.stats")
            .WithSummary("Get every table's estimated row count in a database, from Postgres statistics.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound);

        db.MapGet("/tables/{table}", GetTableAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("table.get")
            .WithSummary("Get one table of a database with its columns and indexes.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.TableNotFound);

        Types.TypeEndpoints.Map(db);
    }

    private static async Task<Ok<SchemaBody>> GetSchemaAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DatabaseDirectory databases,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var target = await databases.ResolveAsync(ProjectOf(tenant), databaseName, cancellationToken).ConfigureAwait(false);
        var schema = await ReadAsync(target, dataSource, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new SchemaBody(schema.Version, schema.UpdatedAt, schema.Document.Tables));
    }

    /// <summary>
    /// The estimates read the statistics catalog in the same transaction as the document, never a row of a project table,
    /// so this is catalog SQL on the app login like <c>schema.get</c>, not tenant SQL (spec 0037, AC-3).
    /// </summary>
    private static async Task<Ok<SchemaStats>> GetStatsAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DatabaseDirectory databases,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        var target = await databases.ResolveAsync(projectId, databaseName, cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var schema = await SchemaStore.ReadAsync(connection, transaction, projectId, target.Id, cancellationToken).ConfigureAwait(false);
        var stats = await SchemaStatsReader.ReadAsync(connection, transaction, target, schema.Document, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        http.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(stats);
    }

    private static async Task<Results<Ok<TableModel>, ProblemResult>> GetTableAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DatabaseDirectory databases,
        [FromRoute(Name = "table")] string table,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (!SqlText.IsName(table))
        {
            return NotFound(table);
        }

        var target = await databases.ResolveAsync(ProjectOf(tenant), databaseName, cancellationToken).ConfigureAwait(false);
        var schema = await ReadAsync(target, dataSource, cancellationToken).ConfigureAwait(false);
        return schema.Document.Find(table) is { } found ? TypedResults.Ok(found) : NotFound(table);
    }

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");

    private static async Task<StoredSchema> ReadAsync(TargetDatabase target, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var projectId = target.Project;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var schema = await SchemaStore.ReadAsync(connection, transaction, projectId, target.Id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return schema;
    }

    private static ProblemResult NotFound(string table) =>
        DatabaseErrors.TableNotFound.Problem(SqlText.IsName(table) ? $"This database has no table {table}." : "This database has no table with that name.");
}
