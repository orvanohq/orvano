using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Database.Databases;

/// <summary>A database to create in the project in <c>Orvano-Project</c>.</summary>
internal sealed class CreateDatabaseRequest
{
    /// <summary>1 to 32 characters: a lowercase letter, then lowercase letters, digits and <c>_</c>. Not <c>default</c> (every project has it), not a reserved name (<c>databases</c>, <c>backups</c>, <c>restores</c>, <c>tables</c>, <c>migrations</c>, <c>schema</c>, <c>transactions</c>, <c>types</c>, <c>sql</c>) and not starting with <c>orvano_</c> or <c>pg_</c>. It never changes.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Name { get; init; }

    /// <summary>The engine. Only <c>postgres</c> exists in this version, which is also the default.</summary>
    [ContractEnum(DatabaseTypes.Postgres)]
    public string? Type { get; init; }
}

/// <summary>The engines a database can have (spec 0094, AC-3). Only Postgres in this version.</summary>
internal static class DatabaseTypes
{
    public const string Postgres = "postgres";
}

/// <summary>A database of the project: its own tables, rules, migrations and SQL console login.</summary>
/// <param name="Id">The database. The <c>default</c> database's ID carries the project ID's own characters.</param>
/// <param name="Name">Its name, used in every per database path. It never changes.</param>
/// <param name="Type">Its engine: <c>postgres</c>. A later version may add others, so read it as a plain string.</param>
/// <param name="Default">Whether this is the project's built in <c>default</c> database, which is never deleted.</param>
/// <param name="TableCount">The number of tables in its schema (0 before its first migration).</param>
/// <param name="CreatedAt">When it was created; the project's creation time for <c>default</c>.</param>
internal sealed record DatabaseInfo(DatabaseId Id, string Name, string Type, bool Default, int TableCount, DateTimeOffset CreatedAt)
{
    public static DatabaseInfo From(DatabaseRecord record, int tableCount) =>
        new(record.Id, record.Name, record.Type, false, tableCount, record.CreatedAt);

    public static DatabaseInfo DefaultOf(ProjectId project, int tableCount, DateTimeOffset createdAt) =>
        new(DatabaseId.DefaultOf(project), DatabaseNames.Default, DatabaseTypes.Postgres, true, tableCount, createdAt);
}

/// <summary>Names the logger of the database endpoints.</summary>
internal sealed class DatabaseEndpointsLog;

/// <summary>
/// The database resource (spec 0094, "API surface"): <c>/v1/databases</c> on the <c>server</c> surface for API keys,
/// and its twin <c>/v1/db/databases</c> on the <c>management</c> surface for members and agents. The twins share every
/// handler and differ only by path, surface, name and access mark.
/// </summary>
internal static partial class DatabaseEndpoints
{
    private const string ListDatabasesTool = """
        List the project's databases, default first, then by name, one page at a time (limit 1 to 200, default 50; pass the answer's next_cursor as cursor for the next page). Each has a name, type (postgres), table_count and default (true only for default). Every other database tool takes a database name; default is the one every project has.
        """;

    private const string CreateDatabaseTool = """
        Create a database in the project: its own tables, rules, migrations and SQL console, apart from default and every other database. name: 1 to 32 characters, a lowercase letter then lowercase letters, digits and _; not default or a reserved name; it never changes. type: postgres (the only engine, and the default). Then plan tables in it with plan_migration, passing the database name.
        """;

    private static readonly ErrorDefinition[] CreateErrors =
    [
        ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseExists, DatabaseErrors.LimitReached,
    ];

    /// <summary>Maps <c>/v1/databases</c>, tagged <c>server</c>, for API keys with the database scopes.</summary>
    public static void MapServer(RouteGroupBuilder v1)
    {
        var databases = v1.MapGroup("/databases").WithSurface(ApiSurface.Server).RequiresProject();
        databases.MapGet("", ListAsync)
            .RequiresScope(ApiScopes.DatabaseRead)
            .WithName("database.list")
            .WithSummary("List the project's databases: default first, then by name.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        databases.MapPost("", CreateAsync)
            .RequiresScope(ApiScopes.DatabaseWrite)
            .WithName("database.create")
            .WithSummary("Create a database with its own tables, rules, migrations and SQL console. Only postgres exists in this version.")
            .WithErrors(CreateErrors);

        databases.MapGet("/{database}", GetAsync)
            .RequiresScope(ApiScopes.DatabaseRead)
            .WithName("database.get")
            .WithSummary("Get one of the project's databases by name.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound);

        MapServerDelete(databases);
    }

    /// <summary>Maps <c>/v1/db/databases</c>, tagged <c>management</c>, for members by role and agents by scope.</summary>
    public static void MapManagement(RouteGroupBuilder v1)
    {
        var databases = v1.MapGroup("/db/databases").WithSurface(ApiSurface.Management).RequiresProject();
        databases.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("project_database.list")
            .WithSummary("List the project's databases: default first, then by name.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("list_databases", "List databases", ListDatabasesTool);

        databases.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.DatabaseWrite)
            .WithName("project_database.create")
            .WithSummary("Create a database with its own tables, rules, migrations and SQL console. Only postgres exists in this version.")
            .WithErrors([.. CreateErrors, AccessErrors.CsrfFailed])
            .McpTool("create_database", "Create a database", CreateDatabaseTool);

        databases.MapGet("/{database}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("project_database.get")
            .WithSummary("Get one of the project's databases by name.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound);

        MapManagementDelete(databases);
    }

    private static async Task<Results<Ok<Page<DatabaseInfo>>, ProblemResult>> ListAsync(
        PageRequest page,
        ITenantContext tenant,
        IProjectDirectory projects,
        Npgsql.NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        string? after = null;
        if (page.AfterKeys(1) is { } keys)
        {
            if (keys[0].ValueKind != System.Text.Json.JsonValueKind.String || keys[0].GetString() is not { } name || !DatabaseNames.IsName(name))
            {
                throw PageRequest.InvalidCursor();
            }

            after = name;
        }

        var projectId = ProjectOf(tenant);
        // Spec 0094, AC-6: default only ever leads the first page and counts toward the limit; after=default reads the
        // stored databases from the start.
        var first = after is null;
        var storedAfter = after == DatabaseNames.Default ? null : after;
        var project = first ? await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false) : null;
        if (first && project is null)
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        var take = first ? page.Limit : page.Limit + 1;
        IReadOnlyList<DatabaseRecord> stored;
        IReadOnlyDictionary<DatabaseId, int> counts;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            stored = await DatabaseStore.ListAsync(connection, transaction, projectId, storedAfter, take, cancellationToken).ConfigureAwait(false);
            List<DatabaseId> ids = [.. stored.Select(d => d.Id)];
            if (first)
            {
                ids.Add(DatabaseId.DefaultOf(projectId));
            }

            counts = await DatabaseStore.TableCountsAsync(connection, transaction, projectId, ids, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        List<DatabaseInfo> items = [];
        if (first)
        {
            var defaultId = DatabaseId.DefaultOf(projectId);
            items.Add(DatabaseInfo.DefaultOf(projectId, counts.GetValueOrDefault(defaultId), project!.CreatedAt));
        }

        items.AddRange(stored.Select(d => DatabaseInfo.From(d, counts.GetValueOrDefault(d.Id))));
        return TypedResults.Ok(page.ToPage(items, d => [d.Name]));
    }

    private static async Task<Results<Ok<DatabaseInfo>, ProblemResult>> GetAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        ITenantContext tenant,
        IProjectDirectory projects,
        Npgsql.NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        var found = await FindAsync(projectId, databaseName, projects, dataSource, cancellationToken).ConfigureAwait(false);
        return found is null ? NotFound(databaseName) : TypedResults.Ok(found);
    }

    private static async Task<Results<Created<DatabaseInfo>, ProblemResult>> CreateAsync(
        CreateDatabaseRequest request,
        HttpContext http,
        ITenantContext tenant,
        DatabaseSchemas schemas,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        IOptions<DatabaseModuleOptions> options,
        TimeProvider time,
        ILogger<DatabaseEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new List<FieldError>();
        if (request.Name != DatabaseNames.Default)
        {
            if (!DatabaseNames.IsName(request.Name))
            {
                errors.Add(new FieldError("body", "name", "invalid_name",
                    "A database name is 1 to 32 characters: a lowercase letter, then lowercase letters, digits and _."));
            }
            else if (DatabaseNames.IsReserved(request.Name))
            {
                errors.Add(new FieldError("body", "name", "reserved_name",
                    $"{request.Name} is reserved: it is a path segment or starts with orvano_ or pg_. Pick another name."));
            }
        }

        var type = request.Type ?? DatabaseTypes.Postgres;
        if (type != DatabaseTypes.Postgres)
        {
            errors.Add(new FieldError("body", "type", "unsupported_type", "Only postgres databases exist in this version."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        if (request.Name == DatabaseNames.Default)
        {
            return NameTaken(request.Name);
        }

        var (projectId, organizationId) = TenantOf(tenant);
        var now = time.GetUtcNow();
        var actor = StoredActor.From(tenant.Actor);
        var record = new DatabaseRecord(DatabaseId.New(), request.Name, type, now, actor.Type, actor.Id);
        var limit = options.Value.Databases.MaxPerProject;

        await using var connection = await schemas.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Spec 0094, AC-5: a create waits for, or loses to, a delete of the project; the lock makes creates take turns
        // before they count and name, so the cap and the name hold.
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await DatabaseStore.LockAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await DatabaseStore.CountAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false) + 1 >= limit)
        {
            return DatabaseErrors.LimitReached.Problem(
                $"The project already holds {limit} databases counting default, the most this instance allows (Database:Databases:MaxPerProject).");
        }

        if (await DatabaseStore.FindAsync(connection, transaction, projectId, request.Name, forUpdate: false, cancellationToken).ConfigureAwait(false) is not null)
        {
            return NameTaken(request.Name);
        }

        await schemas.CreateAsync(connection, transaction, projectId, record.Id, cancellationToken).ConfigureAwait(false);
        await DatabaseStore.InsertAsync(connection, transaction, projectId, record, cancellationToken).ConfigureAwait(false);
        await SchemaStore.EnsureAsync(connection, transaction, projectId, record.Id, now, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, DatabaseCreated.Definition, organizationId, projectId, null,
            new DatabaseCreated(record.Id, record.Name, record.Type), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(DatabaseCreated.Type, "database", record.Id.ToString(),
            AuditDiff.Of(null, [("id", record.Id.ToString()), ("name", record.Name), ("type", record.Type)]), organizationId, projectId, now),
            cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            LogCreated(logger, record.Id, projectId);
        }

        return ApiResults.Created($"{http.Request.PathBase}{http.Request.Path}/{record.Name}", DatabaseInfo.From(record, 0));
    }

    /// <summary>The database named <paramref name="name"/>, or null when the project lacks it (or the name is not one).</summary>
    private static async Task<DatabaseInfo?> FindAsync(ProjectId projectId, string name, IProjectDirectory projects, Npgsql.NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (name != DatabaseNames.Default && (!DatabaseNames.IsName(name) || DatabaseNames.IsReserved(name)))
        {
            return null;
        }

        DateTimeOffset? projectCreatedAt = null;
        if (name == DatabaseNames.Default)
        {
            var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
            if (project is null)
            {
                return null;
            }

            projectCreatedAt = project.CreatedAt;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        DatabaseInfo? found;
        if (projectCreatedAt is { } createdAt)
        {
            var id = DatabaseId.DefaultOf(projectId);
            var counts = await DatabaseStore.TableCountsAsync(connection, transaction, projectId, [id], cancellationToken).ConfigureAwait(false);
            found = DatabaseInfo.DefaultOf(projectId, counts.GetValueOrDefault(id), createdAt);
        }
        else
        {
            var record = await DatabaseStore.FindAsync(connection, transaction, projectId, name, forUpdate: false, cancellationToken).ConfigureAwait(false);
            var counts = record is null
                ? new Dictionary<DatabaseId, int>()
                : await DatabaseStore.TableCountsAsync(connection, transaction, projectId, [record.Id], cancellationToken).ConfigureAwait(false);
            found = record is null ? null : DatabaseInfo.From(record, counts.GetValueOrDefault(record.Id));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return found;
    }

    private static ProblemResult NotFound(string name) =>
        DatabaseErrors.DatabaseNotFound.Problem(DatabaseNames.IsName(name) ? $"This project has no database {name}." : "This project has no database with that name.");

    private static ProblemResult NameTaken(string name) =>
        DatabaseErrors.DatabaseExists.Problem($"This project already has a database named {name}.", "Pick another name; a database's name never changes.");

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");

    private static (ProjectId ProjectId, OrganizationId OrganizationId) TenantOf(ITenantContext tenant) =>
        (ProjectOf(tenant), tenant.OrganizationId ?? throw new InvalidOperationException("A caller in a project has an organization."));

    [LoggerMessage(Level = LogLevel.Information, Message = "Created database {DatabaseId} in project {ProjectId}")]
    private static partial void LogCreated(ILogger logger, DatabaseId databaseId, ProjectId projectId);
}
