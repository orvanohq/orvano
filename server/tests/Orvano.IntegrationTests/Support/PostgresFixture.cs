using Npgsql;
using Testcontainers.PostgreSql;

namespace Orvano.IntegrationTests;

/// <summary>
/// A real Postgres 17, the same tag as Compose and the AppHost. One per test class that uses it. The default owner is
/// a plain login with <c>CREATEROLE</c> that owns its database, not a superuser (spec 0005, AC-7), so the whole suite
/// proves Orvano runs on a managed Postgres too.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private const string Password = "owner-password";
    private int _databases;

    public PostgreSqlContainer Container { get; } = new PostgreSqlBuilder("postgres:17").Build();

    /// <summary>The default database <c>orvano</c>, owned by the plain login <c>orvano_owner</c>.</summary>
    public string ConnectionString { get; private set; } = "";

    /// <summary>The container's superuser, for test setup that a self hoster would do by hand.</summary>
    public string SuperuserConnectionString => Container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await Container.StartAsync();
        ConnectionString = await CreateDatabaseAsync("orvano_owner", "orvano");
    }

    /// <summary>A fresh database owned by a fresh plain login, so a test can start from empty.</summary>
    public Task<string> CreateDatabaseAsync()
    {
        var n = Interlocked.Increment(ref _databases);
        return CreateDatabaseAsync($"owner_{n}", $"db_{n}");
    }

    /// <summary>
    /// What an administrator runs once on a Postgres whose Orvano owner is no superuser (spec 0101, AC-2), read from the
    /// docs page, so the suite proves the published text.
    /// </summary>
    public static string AdministratorStatement(string owner)
    {
        var page = File.ReadAllText(Path.Combine(ContractCases.RepoRoot, "website", "src", "content", "docs", "docs", "database", "sql-console.mdx"));
        var start = page.IndexOf("<<'SQL'\n", StringComparison.Ordinal) + "<<'SQL'\n".Length;
        var statement = page[start..page.IndexOf("\nSQL\n", start, StringComparison.Ordinal)];
        return statement.Replace("'orvano'", $"'{owner}'", StringComparison.Ordinal).Replace("'orvano_app'", $"'{owner}_app'", StringComparison.Ordinal);
    }

    /// <summary>A fresh database whose administrator ran nothing for it.</summary>
    public Task<string> CreateUntouchedDatabaseAsync()
    {
        var n = Interlocked.Increment(ref _databases);
        return CreateDatabaseAsync($"owner_{n}", $"db_{n}", touched: false);
    }

    private async Task<string> CreateDatabaseAsync(string owner, string database, bool touched = true)
    {
        await using var connection = new NpgsqlConnection(SuperuserConnectionString);
        await connection.OpenAsync();
        foreach (var sql in new[]
                 {
                     $"CREATE ROLE {owner} LOGIN CREATEROLE PASSWORD '{Password}'",
                     $"CREATE DATABASE {database} OWNER {owner}",
                 })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        if (touched)
        {
            // Not pooled: a superuser's idle connection would keep the owner login from dropping its own database.
            var superuser = SuperuserFor(new NpgsqlConnectionStringBuilder { Database = database }.ConnectionString);
            await using var inside = new NpgsqlConnection(superuser + ";Pooling=false");
            await inside.OpenAsync();
            await using var command = new NpgsqlCommand(AdministratorStatement(owner), inside);
            await command.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(SuperuserConnectionString)
        {
            Database = database,
            Username = owner,
            Password = Password,
        }.ConnectionString;
    }

    /// <summary>The superuser connection string for one database.</summary>
    public string SuperuserFor(string connectionString) =>
        new NpgsqlConnectionStringBuilder(SuperuserConnectionString) { Database = new NpgsqlConnectionStringBuilder(connectionString).Database }.ConnectionString;

    public async ValueTask DisposeAsync() => await Container.DisposeAsync();
}
