using System.Globalization;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Database;

/// <summary>Which of the project's two roles a tenant transaction runs under.</summary>
public enum TenantAccess
{
    /// <summary>The project's <c>api</c> role: callers that obey permission rules.</summary>
    Rules,

    /// <summary>The project's <c>owner</c> role: server keys and the <c>admin</c> scope.</summary>
    Bypass,
}

/// <summary>
/// The one way to open a database transaction for a project (spec 0005, "Tenant transaction"). Scoped, so its
/// transactions know whether the request is a dry run (spec 0006).
/// </summary>
public interface ITenantDatabase
{
    /// <summary>
    /// Opens a connection as the app login, begins a transaction and switches it to the project's role, the schema of
    /// one of its databases alone (spec 0094, AC-12), claims and timeouts, for this transaction only. Throws
    /// <see cref="ProjectNotProvisionedException"/> when the project's roles do not exist and
    /// <see cref="DatabaseNotReadyException"/> before startup has finished.
    /// </summary>
    Task<TenantTransaction> BeginAsync(ProjectId project, DatabaseId database, TenantAccess access, string? claimsJson, CancellationToken cancellationToken);
}

/// <summary>The project's roles do not exist, so no tenant transaction can run for it.</summary>
public sealed class ProjectNotProvisionedException : Exception
{
    /// <summary>Creates the exception for a project.</summary>
    public ProjectNotProvisionedException(ProjectId project, Exception innerException)
        : base($"The project {project} has no database roles. Restart Orvano to repair them.", innerException)
    {
    }

    /// <summary>Creates the exception.</summary>
    public ProjectNotProvisionedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public ProjectNotProvisionedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    public ProjectNotProvisionedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal sealed class TenantDatabase(NpgsqlDataSource appLogin, DatabaseReadiness readiness, IOptions<DatabaseOptions> options, IDryRunContext dryRun, CommitSignals signals) : ITenantDatabase
{
    private const string Sql = """
        SELECT set_config('orvano.project_id', $1, true),
               set_config('orvano.claims',     $2, true),
               set_config('search_path',       $3, true),
               set_config('statement_timeout', $4, true),
               set_config('lock_timeout',      $5, true),
               set_config('role',              $6, true)
        """;

    public async Task<TenantTransaction> BeginAsync(ProjectId project, DatabaseId database, TenantAccess access, string? claimsJson, CancellationToken cancellationToken)
    {
        readiness.ThrowIfNotReady();

        var limits = options.Value.Tenant;
        var role = access == TenantAccess.Bypass ? ProjectSchema.OwnerRole(project) : ProjectSchema.ApiRole(project);
        var limit = new StatementLimit(access == TenantAccess.Bypass ? limits.BypassStatementTimeout : limits.RulesStatementTimeout);
        var searchPath = ProjectSchema.Quote(ProjectSchema.SchemaName(project, database));

        var connection = await appLogin.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await using var command = new NpgsqlCommand(Sql, connection, transaction);
            command.Parameters.Add(Text(project.Value.ToString()));
            command.Parameters.Add(Text(claimsJson ?? "{}"));
            command.Parameters.Add(Text(searchPath));
            command.Parameters.Add(Text(limit.Setting));
            command.Parameters.Add(Text(Milliseconds(limits.LockTimeout)));
            command.Parameters.Add(Text(role));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return new TenantTransaction(connection, transaction, role, searchPath, limit, dryRun, signals);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidParameterValue)
        {
            await DisposeAsync(connection, transaction).ConfigureAwait(false);
            throw new ProjectNotProvisionedException(project, exception);
        }
        catch
        {
            await DisposeAsync(connection, transaction).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DisposeAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        if (transaction is not null)
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private static string Milliseconds(TimeSpan value) => ((long)value.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };
}
