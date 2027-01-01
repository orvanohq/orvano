using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Modules.Logs.Partitions;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;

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
    public async Task A_row_statement_runs_to_the_bypass_limit_then_answers_query_timeout()
    {
        await using var run = await StartAsync(new() { ["Database:Tenant:BypassStatementTimeout"] = "00:00:06" });
        var (project, key) = await run.Client.RowsProjectAsync(run.Admin, Table("posts", ("title", "text")));
        await ExecuteAsync(run.Superuser, $"""
            CREATE FUNCTION public.slow_row() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS
                $$ BEGIN PERFORM pg_catalog.pg_sleep(NEW.title::int); RETURN NEW; END $$;
            CREATE TRIGGER slow_row BEFORE INSERT ON "{project}"."posts" FOR EACH ROW EXECUTE FUNCTION public.slow_row();
            """);

        await run.Client.InsertAsync(key, project, "posts", new { title = $"{ClientDefault + 1}" });
        await run.Client.RowsProblemAsync(Rows(HttpMethod.Post, "posts", key, project, new { title = "20" }), HttpStatusCode.ServiceUnavailable, "db.query_timeout");

        Assert.Single(await run.Client.ListAsync(key, project, "posts"));
    }

    [Fact]
    public async Task An_audit_query_runs_to_its_own_limit_then_answers_query_timeout()
    {
        await using var run = await StartAsync(new() { ["Audit:QueryTimeout"] = "00:00:05" });
        await using var held = await run.LockAsync("core.audit_events");

        await ProblemAsync(await run.Client.SendAsync(Request(HttpMethod.Get, "/v1/audit_events?action=project.*", run.Admin), Cancel),
            HttpStatusCode.ServiceUnavailable, "audit_event.query_timeout");
    }

    [Fact]
    public async Task A_log_search_runs_to_its_own_limit_then_answers_too_broad()
    {
        await using var run = await StartAsync(new() { ["Logs:Search:Timeout"] = "00:00:05" });
        var project = await run.Client.CreateProjectIdAsync(run.Admin, "Logs", Cancel);
        await using var held = await run.LockAsync("logs.entries");

        await ProblemAsync(await run.Client.SendAsync(InProject(HttpMethod.Get, "/v1/logs", run.Admin, project), Cancel),
            (HttpStatusCode)422, "logs.search_too_broad");
    }

    [Fact]
    public async Task A_log_partition_drop_may_run_to_its_own_limit()
    {
        await using var run = await StartAsync();
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-9);
        await ExecuteAsync(run.Superuser, $"CREATE TABLE logs.{LogPartitions.NameOf(day)} PARTITION OF logs.entries FOR VALUES FROM ('{day:yyyy-MM-dd}') TO ('{day.AddDays(1):yyyy-MM-dd}')");
        await run.SlowDdlAsync("DROP TABLE", ClientDefault + 2);

        Assert.Equal(1, await run.Host.Services.GetRequiredService<LogPartitions>().DropExpiredAsync(Cancel));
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

        /// <summary>Holds a table until disposed, so every query on it waits.</summary>
        public async Task<NpgsqlConnection> LockAsync(string table)
        {
            var connection = new NpgsqlConnection(Superuser + ";Pooling=false");
            await connection.OpenAsync(Cancel);
            await using var command = new NpgsqlCommand($"BEGIN; LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", connection);
            await command.ExecuteNonQueryAsync(Cancel);
            return connection;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
        }
    }
}
