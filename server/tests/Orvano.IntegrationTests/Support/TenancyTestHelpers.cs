using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Projects.Provisioning;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.IntegrationTests;

/// <summary>Seeds and inspects the database the way later features will, through owner and superuser connections.</summary>
public static class TenancyTestHelpers
{
    /// <summary>The account every test change is made by.</summary>
    public static readonly Actor TestActor = new(ActorType.Account, Guid.CreateVersion7(), "test@orvano.example.com");

    /// <summary>
    /// The scoped tenant database (spec 0006 made it scoped, so its transactions know about dry runs), from a scope of
    /// its own. Nothing in that scope needs disposing.
    /// </summary>
    internal static ITenantDatabase TenantDatabaseOf(IServiceProvider services) =>
        services.CreateAsyncScope().ServiceProvider.GetRequiredService<ITenantDatabase>();

    /// <summary>Inserts an organization with a raw statement. In the product, feature 12 creates it.</summary>
    public static async Task<OrganizationId> SeedOrganizationAsync(string ownerConnectionString, CancellationToken cancellationToken)
    {
        var id = OrganizationId.New();
        await ExecuteAsync(ownerConnectionString,
            "INSERT INTO projects.organizations (id, name, slug, created_at, updated_at) VALUES ($1, 'Acme', $2, now(), now())",
            cancellationToken, id.Value, "acme-" + OrvanoId.FormatSuffix(id.Value)[^8..]);
        return id;
    }

    /// <summary>Creates a project through the provisioner, in a scope whose tenant context holds <see cref="TestActor"/>.</summary>
    internal static async Task<CreateProjectResult> CreateProjectAsync(IServiceProvider services, OrganizationId organization, string name, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(TestActor, organization);
        return await scope.ServiceProvider.GetRequiredService<ProjectProvisioner>().CreateAsync(organization, name, cancellationToken);
    }

    internal static async Task<ProjectId> CreatedProjectAsync(IServiceProvider services, OrganizationId organization, string name, CancellationToken cancellationToken) =>
        Assert.IsType<CreateProjectResult.Created>(await CreateProjectAsync(services, organization, name, cancellationToken)).ProjectId;

    public static async Task ExecuteAsync(string connectionString, string sql, CancellationToken cancellationToken, params object[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task<T?> ScalarAsync<T>(string connectionString, string sql, CancellationToken cancellationToken, params object[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? default : (T)result;
    }

    public static async Task<List<string>> ColumnAsync(string connectionString, string sql, CancellationToken cancellationToken, params object[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            values.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) ?? "");
        }

        return values;
    }

    /// <summary>Asserts that the action fails with the given Postgres error code.</summary>
    public static async Task<PostgresException> AssertPostgresErrorAsync(string sqlState, Func<Task> action)
    {
        var exception = await Record.ExceptionAsync(action);
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                Assert.Equal(sqlState, postgres.SqlState);
                return postgres;
            }
        }

        Assert.Fail($"Expected Postgres error {sqlState}, got: {exception?.ToString() ?? "no error"}");
        throw new InvalidOperationException("unreachable");
    }
}
