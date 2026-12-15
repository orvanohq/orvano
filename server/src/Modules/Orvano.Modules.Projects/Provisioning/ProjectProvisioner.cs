using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Projects.Domain;
using Orvano.Modules.Projects.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Provisioning;

/// <summary>What <see cref="ProjectProvisioner.CreateAsync"/> returns.</summary>
internal abstract record CreateProjectResult
{
    private CreateProjectResult()
    {
    }

    /// <summary>
    /// The project, its row, roles, schema, event and audit row were committed together (or, in a dry run, would have
    /// been). Carries the project as built, so a dry run answers without reading the rolled back row.
    /// </summary>
    public sealed record Created(Project Project) : CreateProjectResult
    {
        /// <summary>The new project's ID.</summary>
        public ProjectId ProjectId => Project.Id;
    }

    /// <summary>The organization already has a project with this name, ignoring case. Nothing was created.</summary>
    public sealed record NameTaken : CreateProjectResult;

    /// <summary>The organization does not exist. Nothing was created.</summary>
    public sealed record OrganizationNotFound : CreateProjectResult;

    /// <summary>The name breaks the naming rules. Nothing was created. <paramref name="Code"/> is the field code.</summary>
    public sealed record InvalidName(string Code, string Reason) : CreateProjectResult;
}

/// <summary>What <see cref="ProjectProvisioner.DeleteAsync"/> returns.</summary>
internal abstract record DeleteProjectResult
{
    private DeleteProjectResult()
    {
    }

    /// <summary>
    /// The project, its platforms, API keys, schema, roles and data key are gone, with the event and audit row (or, in a dry
    /// run, would have been).
    /// </summary>
    public sealed record Deleted(string Name, long Platforms) : DeleteProjectResult;

    /// <summary>No project of the organization has the ID. Nothing changed.</summary>
    public sealed record NotFound : DeleteProjectResult;

    /// <summary>A lock the delete needs was held longer than <c>Projects:DeleteLockTimeout</c>. Nothing changed.</summary>
    public sealed record Busy : DeleteProjectResult;
}

/// <summary>
/// Makes and repairs a project's schema and roles (spec 0005, "The provisioner"). Raw Npgsql on an owner connection,
/// all SQL schema qualified, every identifier built only from the project ID's text.
/// </summary>
internal sealed partial class ProjectProvisioner(
    OwnerDataSource owner,
    ProjectSqlLogin sqlLogin,
    DatabaseReadiness readiness,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    ISecretKeys secretKeys,
    IDryRunContext dryRun,
    IOptions<ProjectsOptions> options,
    TimeProvider time,
    ILogger<ProjectProvisioner> logger)
{
    private const string Insert = """
        INSERT INTO projects.projects (id, organization_id, name, created_at, updated_at)
        VALUES ($1, $2, $3, $4, $4)
        """;

    private const string ReadRole = """
        SELECT rolsuper, rolcreaterole, rolcreatedb, rolreplication, rolbypassrls, rolcanlogin, rolinherit
        FROM pg_catalog.pg_roles WHERE rolname = $1
        """;

    private const string RoleAttributes = "NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS";

    /// <summary>
    /// Creates a project in one owner transaction: the row, both roles, the schema, the <c>project.created</c> event
    /// and its audit row. Any failure leaves none of them behind.
    /// </summary>
    public async Task<CreateProjectResult> CreateAsync(OrganizationId organizationId, string name, CancellationToken cancellationToken)
    {
        readiness.ThrowIfNotReady();

        if (!ProjectName.TryCreate(name, out var projectName, out var code, out var reason))
        {
            return new CreateProjectResult.InvalidName(code, reason);
        }

        var project = Project.Create(organizationId, projectName, time.GetUtcNow());

        await using var connection = await owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var insert = new NpgsqlCommand(Insert, connection, transaction))
            {
                insert.Parameters.Add(new NpgsqlParameter { Value = project.Id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
                insert.Parameters.Add(new NpgsqlParameter { Value = organizationId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
                insert.Parameters.Add(new NpgsqlParameter { Value = project.Name.Value, NpgsqlDbType = NpgsqlDbType.Text });
                insert.Parameters.Add(new NpgsqlParameter { Value = project.CreatedAt, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var ownerRole = ProjectSchema.Quote(ProjectSchema.OwnerRole(project.Id));
            var api = ProjectSchema.Quote(ProjectSchema.ApiRole(project.Id));
            await ExecuteAsync(connection, transaction, cancellationToken,
                $"CREATE ROLE {ownerRole} {RoleAttributes}",
                $"CREATE ROLE {api} {RoleAttributes}");
            await GrantAndCreateSchemaAsync(connection, transaction, project.Id, ifNotExists: false, cancellationToken).ConfigureAwait(false);
            await sqlLogin.EnsureRoleAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);

            await outbox.WriteAsync(connection, transaction, ProjectCreated.Definition, organizationId, project.Id, resource: null,
                new ProjectCreated(project.Id, organizationId, project.Name.Value), project.CreatedAt, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, transaction,
                new AuditEntry(ProjectCreated.Type, "project", project.Id.ToString(), AuditDiff.Of(null, [("name", project.Name.Value)]), organizationId, project.Id, project.CreatedAt), cancellationToken).ConfigureAwait(false);

            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ProjectsDbContext.NameIndex })
        {
            return new CreateProjectResult.NameTaken();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return new CreateProjectResult.OrganizationNotFound();
        }

        LogCreated(logger, project.Id);
        return new CreateProjectResult.Created(project);
    }

    /// <summary>
    /// Deletes a project in one owner transaction (spec 0012, "Delete a project"): its platforms, its schema with
    /// everything in it, both roles and whatever they own, the row, the data key, then <c>project.deleted</c> and its
    /// audit row. Any failure leaves all of them. A dry run stops after counting the platforms, so it never takes the
    /// schema's locks or touches the roles.
    /// </summary>
    public async Task<DeleteProjectResult> DeleteAsync(OrganizationId organizationId, ProjectId projectId, CancellationToken cancellationToken)
    {
        readiness.ThrowIfNotReady();
        var now = time.GetUtcNow();
        var schema = ProjectSchema.Quote(ProjectSchema.SchemaName(projectId));
        string[] roles = [ProjectSchema.OwnerRole(projectId), ProjectSchema.ApiRole(projectId), ProjectSchema.SqlRole(projectId)];

        await using var connection = await owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var timeout = new NpgsqlCommand("SELECT set_config('lock_timeout', $1, true)", connection, transaction))
            {
                timeout.Parameters.Add(new NpgsqlParameter { Value = options.Value.DeleteLockTimeoutSetting, NpgsqlDbType = NpgsqlDbType.Text });
                await timeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            string name;
            await using (var find = new NpgsqlCommand("SELECT name FROM projects.projects WHERE id = $1 AND organization_id = $2 FOR UPDATE", connection, transaction))
            {
                find.Parameters.Add(Uuid(projectId.Value));
                find.Parameters.Add(Uuid(organizationId.Value));
                if (await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string found)
                {
                    return new DeleteProjectResult.NotFound();
                }

                name = found;
            }

            long platforms;
            await using (var count = new NpgsqlCommand("SELECT count(*) FROM projects.platforms WHERE project_id = $1", connection, transaction))
            {
                count.Parameters.Add(Uuid(projectId.Value));
                platforms = (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }

            long apiKeys;
            await using (var count = new NpgsqlCommand("SELECT count(*) FROM projects.api_keys WHERE project_id = $1", connection, transaction))
            {
                count.Parameters.Add(Uuid(projectId.Value));
                apiKeys = (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }

            if (!dryRun.Active)
            {
                await using (var delete = new NpgsqlCommand("DELETE FROM projects.platforms WHERE project_id = $1", connection, transaction))
                {
                    delete.Parameters.Add(Uuid(projectId.Value));
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                // Spec 0013: one statement, so a whole roll chain goes at once (the successor key is checked at its end).
                await using (var delete = new NpgsqlCommand("DELETE FROM projects.api_keys WHERE project_id = $1", connection, transaction))
                {
                    delete.Parameters.Add(Uuid(projectId.Value));
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await ExecuteAsync(connection, transaction, cancellationToken, $"DROP SCHEMA IF EXISTS {schema} CASCADE").ConfigureAwait(false);
                var existing = await ExistingRolesAsync(connection, transaction, roles, cancellationToken).ConfigureAwait(false);
                foreach (var role in existing)
                {
                    // DROP OWNED needs the role's privileges, so the owner login holds the role with INHERIT for
                    // the rest of this transaction, which ends by dropping it. Run as the owner login (not as the
                    // role), it also revokes what the owner login granted the role outside its schema, which the
                    // role itself could not revoke.
                    var quoted = ProjectSchema.Quote(role);
                    await ExecuteAsync(connection, transaction, cancellationToken,
                        $"GRANT {quoted} TO CURRENT_USER WITH INHERIT TRUE, SET TRUE",
                        $"DROP OWNED BY {quoted}").ConfigureAwait(false);
                }

                if (existing.Count > 0)
                {
                    await ExecuteAsync(connection, transaction, cancellationToken, $"DROP ROLE IF EXISTS {string.Join(", ", existing.Select(ProjectSchema.Quote))}").ConfigureAwait(false);
                }

                await using (var delete = new NpgsqlCommand("DELETE FROM projects.projects WHERE id = $1", connection, transaction))
                {
                    delete.Parameters.Add(Uuid(projectId.Value));
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await secretKeys.DeleteProjectKeyAsync(connection, transaction, projectId, now, cancellationToken).ConfigureAwait(false);
            }

            await outbox.WriteAsync(connection, transaction, ProjectDeleted.Definition, organizationId, projectId, resource: null,
                new ProjectDeleted(projectId, organizationId, name), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, transaction, new AuditEntry(ProjectDeleted.Type, "project", projectId.ToString(),
                AuditDiff.Of([("name", name), ("platforms", platforms), ("api_keys", apiKeys)], null), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);

            if (!dryRun.Active)
            {
                LogDeleted(logger, projectId, platforms);
            }

            return new DeleteProjectResult.Deleted(name, platforms);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected)
        {
            return new DeleteProjectResult.Busy();
        }
    }

    /// <summary>
    /// Makes the project's roles, grants and schema right again, each step safe to repeat, and gives every table and
    /// sequence in its schema back to the project's <c>owner</c> role. Writes no event.
    /// </summary>
    public async Task EnsureAsync(NpgsqlConnection connection, ProjectId project, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await EnsureRoleAsync(connection, transaction, ProjectSchema.OwnerRole(project), cancellationToken).ConfigureAwait(false);
        await EnsureRoleAsync(connection, transaction, ProjectSchema.ApiRole(project), cancellationToken).ConfigureAwait(false);
        await GrantAndCreateSchemaAsync(connection, transaction, project, ifNotExists: true, cancellationToken).ConfigureAwait(false);
        await RepairOwnershipAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await sqlLogin.EnsureRoleAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await EnsureSqlTablesAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes each project's <c>owner</c> and <c>api</c> roles and its SQL login role when missing, in one owner
    /// transaction (spec 0092, AC-15 step 3): an instance restore runs it before the dump, whose grants and policies name them.
    /// </summary>
    public async Task EnsureRolesAsync(IReadOnlyList<ProjectId> projects, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projects);
        await using var connection = await owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in projects)
        {
            await EnsureRoleAsync(connection, transaction, ProjectSchema.OwnerRole(project), cancellationToken).ConfigureAwait(false);
            await EnsureRoleAsync(connection, transaction, ProjectSchema.ApiRole(project), cancellationToken).ConfigureAwait(false);
            await sqlLogin.EnsureRoleExistsAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The module's startup task: runs <see cref="EnsureAsync"/> for every project, on its own owner connection.</summary>
    public async Task RepairAllAsync(CancellationToken cancellationToken)
    {
        await using var connection = await owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var projects = new List<ProjectId>();
        await using (var command = new NpgsqlCommand("SELECT id FROM projects.projects ORDER BY id", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                projects.Add(ProjectId.From(reader.GetGuid(0)));
            }
        }

        foreach (var project in projects)
        {
            await EnsureAsync(connection, project, cancellationToken).ConfigureAwait(false);
        }

        LogRepaired(logger, projects.Count);
    }

    private async Task GrantAndCreateSchemaAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, bool ifNotExists, CancellationToken cancellationToken)
    {
        var ownerRole = ProjectSchema.Quote(ProjectSchema.OwnerRole(project));
        var apiRole = ProjectSchema.Quote(ProjectSchema.ApiRole(project));
        var schema = ProjectSchema.Quote(ProjectSchema.SchemaName(project));
        var app = "\"" + owner.Logins.AppUser + "\"";

        // The owner login holds the owner role with INHERIT (spec 0092): pg_dump of the whole database reads every
        // project's tables, which a plain (non superuser) owner login may do only through the role that owns them.
        // The app login keeps INHERIT FALSE, so row level security stays its wall.
        await ExecuteAsync(connection, transaction, cancellationToken,
            $"GRANT {ownerRole}, {apiRole} TO {app} WITH INHERIT FALSE, SET TRUE",
            $"GRANT {ownerRole} TO CURRENT_USER WITH INHERIT TRUE, SET TRUE",
            ifNotExists ? $"CREATE SCHEMA IF NOT EXISTS {schema}" : $"CREATE SCHEMA {schema}",
            $"GRANT USAGE, CREATE ON SCHEMA {schema} TO {ownerRole}",
            $"GRANT USAGE ON SCHEMA {schema} TO {apiRole}");
    }

    // A missing role gets the full attribute list. A present one only ever gets NOLOGIN and NOINHERIT: Postgres 16
    // and later refuse a non superuser that changes the other attributes, so those are checked and reported instead.
    private static async Task EnsureRoleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string role, CancellationToken cancellationToken)
    {
        bool[]? state = null;
        await using (var read = new NpgsqlCommand(ReadRole, connection, transaction))
        {
            read.Parameters.Add(new NpgsqlParameter { Value = role, NpgsqlDbType = NpgsqlDbType.Text });
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                state = [.. Enumerable.Range(0, 7).Select(reader.GetBoolean)];
            }
        }

        var quoted = ProjectSchema.Quote(role);
        if (state is null)
        {
            await ExecuteAsync(connection, transaction, cancellationToken, $"CREATE ROLE {quoted} {RoleAttributes}").ConfigureAwait(false);
            return;
        }

        string[] names = ["SUPERUSER", "CREATEROLE", "CREATEDB", "REPLICATION", "BYPASSRLS"];
        for (var i = 0; i < names.Length; i++)
        {
            if (state[i])
            {
                throw new DatabaseStartupException($"The project role '{role}' has {names[i]}. Remove it by hand (ALTER ROLE as a superuser); project roles must be plain.");
            }
        }

        if (state[5] || state[6])
        {
            await ExecuteAsync(connection, transaction, cancellationToken, $"ALTER ROLE {quoted} NOLOGIN NOINHERIT").ConfigureAwait(false);
        }
    }

    // The SQL login's grants and policy on every table (spec 0039, AC-2 and AC-5), as the owner role, inside a savepoint
    // with a 5 second lock timeout: CREATE POLICY locks the table, and a table held longer is left for the next start
    // or apply rather than holding startup.
    private async Task EnsureSqlTablesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction, cancellationToken,
            "SAVEPOINT orvano_sql_tables",
            "SET LOCAL lock_timeout = '5s'",
            $"SET LOCAL ROLE {ProjectSchema.Quote(ProjectSchema.OwnerRole(project))}").ConfigureAwait(false);
        try
        {
            await ProjectSqlLogin.EnsureTablesAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, cancellationToken,
                "SET LOCAL ROLE NONE",
                "SET LOCAL lock_timeout = DEFAULT",
                "RELEASE SAVEPOINT orvano_sql_tables").ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected)
        {
            await ExecuteAsync(connection, transaction, cancellationToken, "ROLLBACK TO SAVEPOINT orvano_sql_tables", "RELEASE SAVEPOINT orvano_sql_tables").ConfigureAwait(false);
            LogSqlTablesSkipped(logger, project);
        }
    }

    private static async Task RepairOwnershipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        // Tables first (their owned sequences follow them), then sequences that belong to no table.
        const string Find = """
            SELECT c.relname, c.relkind
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1
              AND c.relowner <> (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = $2)
              AND (c.relkind IN ('r', 'p')
                   OR (c.relkind = 'S' AND NOT EXISTS (
                         SELECT 1 FROM pg_catalog.pg_depend d
                         WHERE d.objid = c.oid AND d.classid = 'pg_catalog.pg_class'::regclass AND d.deptype IN ('a', 'i'))))
            ORDER BY c.relkind DESC, c.relname
            """;

        var schema = ProjectSchema.SchemaName(project);
        var ownerRole = ProjectSchema.OwnerRole(project);
        var targets = new List<(string Name, char Kind)>();
        await using (var find = new NpgsqlCommand(Find, connection, transaction))
        {
            find.Parameters.Add(new NpgsqlParameter { Value = schema, NpgsqlDbType = NpgsqlDbType.Text });
            find.Parameters.Add(new NpgsqlParameter { Value = ownerRole, NpgsqlDbType = NpgsqlDbType.Text });
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                targets.Add((reader.GetString(0), reader.GetChar(1)));
            }
        }

        foreach (var (name, kind) in targets)
        {
            var target = $"{ProjectSchema.Quote(schema)}.\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
            var statement = kind == 'S' ? "ALTER SEQUENCE" : "ALTER TABLE";
            await ExecuteAsync(connection, transaction, cancellationToken, $"{statement} {target} OWNER TO {ProjectSchema.Quote(ownerRole)}").ConfigureAwait(false);
        }
    }

    private static async Task<List<string>> ExistingRolesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string[] roles, CancellationToken cancellationToken)
    {
        var found = new List<string>();
        await using var command = new NpgsqlCommand("SELECT rolname FROM pg_catalog.pg_roles WHERE rolname = ANY($1) ORDER BY rolname DESC", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = roles, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            found.Add(reader.GetString(0));
        }

        return found;
    }

    private static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken, params string[] statements)
    {
        foreach (var statement in statements)
        {
            await using var command = new NpgsqlCommand(statement, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the project {ProjectId} with its schema and roles")]
    private static partial void LogCreated(ILogger logger, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted the project {ProjectId} with its schema, roles, data key and {Platforms} platforms")]
    private static partial void LogDeleted(ILogger logger, ProjectId projectId, long platforms);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Left the SQL console grants of {ProjectId} for the next start or apply: a table lock was held longer than 5 seconds")]
    private static partial void LogSqlTablesSkipped(ILogger logger, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Checked the schema and roles of {Count} projects")]
    private static partial void LogRepaired(ILogger logger, int count);
}
