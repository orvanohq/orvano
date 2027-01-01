using System.Net;
using Npgsql;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The server's own <c>statement_timeout</c> decides how long a statement runs, never Npgsql's shorter default (spec 0005,
/// AC-12; spec 0028, AC-12). The connection string's default is 3 seconds here, standing in for the real 30, and every
/// limit under test is longer.
/// </summary>
public sealed class StatementLimitTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const int ClientDefault = 3;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_migration_statement_may_run_to_the_promised_limit()
    {
        await using var run = await StartAsync();
        var (project, plan) = await run.PlanIndexAsync();
        await run.SlowDdlAsync("CREATE INDEX", ClientDefault + 2);

        var applied = await JsonAsync(await run.Client.ApplyAsync(run.Admin, project, plan), HttpStatusCode.OK, Cancel);

        Assert.Equal(2, applied.GetProperty("version").GetInt32());
    }

    [Theory]
    [InlineData("Database:Tenant:BypassStatementTimeout", "00:00:05")]
    [InlineData("Database:Migrations:ApplyTimeout", "00:00:10")]
    public async Task A_migration_past_a_limit_answers_migration_failed_and_can_be_applied_again(string setting, string limit)
    {
        await using var run = await StartAsync(new() { [setting] = limit });
        var (project, plan) = await run.PlanIndexAsync();
        await run.SlowDdlAsync("CREATE INDEX", 20);

        var failed = await ProblemAsync(await run.Client.ApplyAsync(run.Admin, project, plan), (HttpStatusCode)422, "db.migration_failed");

        var error = Assert.Single(failed.GetProperty("errors").EnumerateArray());
        Assert.Equal("57014", error.GetProperty("code").GetString());
        Assert.StartsWith("sql[", error.GetProperty("field").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, (await run.Client.SchemaAsync(run.Admin, project)).GetProperty("version").GetInt32());
        using var request = InProject(HttpMethod.Get, $"/v1/db/default/migrations/{plan}", run.Admin, project);
        Assert.Equal("planned", (await JsonAsync(await run.Client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("status").GetString());

        await ExecuteAsync(run.Superuser, "DROP EVENT TRIGGER slow_ddl");
        Assert.Equal(2, (await JsonAsync(await run.Client.ApplyAsync(run.Admin, project, plan), HttpStatusCode.OK, Cancel)).GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task A_startup_migration_runs_as_long_as_it_needs()
    {
        var owner = await OwnerAsync();
        await ExecuteAsync(postgres.SuperuserFor(owner), $"""
            CREATE FUNCTION public.slow_once() RETURNS event_trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
            BEGIN
                IF pg_catalog.to_regclass('public.slept') IS NULL THEN
                    PERFORM pg_catalog.pg_sleep({ClientDefault + 2});
                    CREATE TABLE public.slept ();
                END IF;
            END $$;
            CREATE EVENT TRIGGER slow_once ON ddl_command_start WHEN TAG IN ('CREATE INDEX') EXECUTE FUNCTION public.slow_once();
            """);

        await using var host = await PipelineTestHost.Create(owner, settings: Settings(null), consumers: false).StartAsync(Cancel);

        Assert.Equal("slept", await TenancyTestHelpers.ScalarAsync<string>(owner, "SELECT tablename::text FROM pg_tables WHERE schemaname = 'public'", Cancel));
    }

    private async Task<string> OwnerAsync() =>
        new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync()) { CommandTimeout = ClientDefault }.ConnectionString;

    private async Task<Run> StartAsync(Dictionary<string, string>? settings = null)
    {
        var owner = await OwnerAsync();
        var host = await PipelineTestHost.Create(owner, settings: Settings(settings), consumers: false).StartAsync(Cancel);
        return new Run(host, host.Client(), await host.ClaimAsAdminAsync(Cancel), postgres.SuperuserFor(owner));
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Cancel);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Cancel);
    }

    private sealed record Run(OrvanoAppFactory Host, HttpClient Client, TestSession Admin, string Superuser) : IAsyncDisposable
    {
        /// <summary>A project at version 1 with a planned index on its one table.</summary>
        public async Task<(string Project, string Plan)> PlanIndexAsync()
        {
            var project = await Client.CreateProjectIdAsync(Admin, "Store", Cancel);
            await Client.MigrateAsync(Admin, project, CreateTable("posts"), AddColumn("posts", "title", "text"));
            var plan = await Client.PlannedAsync(Admin, project, Op("create_index", "posts", new { columns = L("title") }));
            return (project, plan.GetProperty("id").GetString()!);
        }

        /// <summary>Makes every statement with this tag take <paramref name="seconds"/> longer, like one on a large table.</summary>
        public Task SlowDdlAsync(string tag, int seconds) => ExecuteAsync(Superuser, $"""
            CREATE FUNCTION public.slow_ddl() RETURNS event_trigger LANGUAGE plpgsql SECURITY DEFINER AS
                $$ BEGIN PERFORM pg_catalog.pg_sleep({seconds}); END $$;
            CREATE EVENT TRIGGER slow_ddl ON ddl_command_start WHEN TAG IN ('{tag}') EXECUTE FUNCTION public.slow_ddl();
            """);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
        }
    }
}
