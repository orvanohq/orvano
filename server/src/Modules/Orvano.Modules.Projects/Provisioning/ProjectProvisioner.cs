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
            await sqlLogin.EnsureRoleAsync(connection, transaction, project.Id, DatabaseId.DefaultOf(project.Id), cancellationToken).ConfigureAwait(false);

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
        string[] roles = [ProjectSchema.OwnerRole(projectId), ProjectSchema.ApiRole(projectId)];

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

                // Spec 0094, AC-20: every database of the project, found in the catalog after the project row lock, which
                // a database create waits on (its project hold). The SQL logins go first, then the schemas, then the
                // owner and api roles.
                foreach (var login in await TenantSchemas.FindSqlLoginsAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
                {
                    await ProjectSqlLogin.DropRoleAsync(connection, transaction, login, cancellationToken).ConfigureAwait(false);
                }

                foreach (var found in await TenantSchemas.FindSchemasAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
                {
                    await ExecuteAsync(connection, transaction, cancellationToken, $"DROP SCHEMA IF EXISTS {ProjectSchema.Quote(found)} CASCADE").ConfigureAwait(false);
                }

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

        // The default database only (spec 0094, AC-20): the Database module repairs every other one after this.
        var database = DatabaseId.DefaultOf(project);
        await TenantSchemas.RepairOwnershipAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false);
        await sqlLogin.EnsureRoleAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false);
        if (!await ProjectSqlLogin.EnsureTablesAsOwnerAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false))
        {
            LogSqlTablesSkipped(logger, project);
        }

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
            await sqlLogin.EnsureRoleExistsAsync(connection, transaction, project, DatabaseId.DefaultOf(project), cancellationToken).ConfigureAwait(false);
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
        var app = "\"" + owner.Logins.AppUser + "\"";

        // The app login keeps INHERIT FALSE, so row level security stays its wall. The default database's schema is
        // made and granted like every other database's (TenantSchemas, spec 0094 AC-5).
        await ExecuteAsync(connection, transaction, cancellationToken, $"GRANT {ownerRole}, {apiRole} TO {app} WITH INHERIT FALSE, SET TRUE").ConfigureAwait(false);
        await TenantSchemas.CreateAsync(connection, transaction, project, DatabaseId.DefaultOf(project), ifNotExists, cancellationToken).ConfigureAwait(false);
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
