using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Database;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Failures a retry cannot fix stop the process with exit code 1 after a <c>Critical</c> log line naming the cause
/// (spec 0005, AC-9, AC-16). These tests read and reset the process wide exit code, so they live in one class and run
/// one after another.
/// </summary>
public sealed class StartupFailureTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_wrong_owner_password_stops_the_process_with_exit_code_1()
    {
        var owner = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync()) { Password = "wrong" }.ConnectionString;

        await AssertFatalAsync(owner, "28P01");
    }

    [Fact]
    public async Task A_missing_database_stops_the_process_with_exit_code_1()
    {
        var owner = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "no_such_database" }.ConnectionString;

        await AssertFatalAsync(owner, "3D000");
    }

    [Fact]
    public async Task A_failed_migration_stops_the_process_with_exit_code_1()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await ExecuteAsync(owner, "CREATE SCHEMA core", Cancel);
        await ExecuteAsync(owner, "CREATE TABLE core.outbox_events (id int)", Cancel);

        await AssertFatalAsync(owner, "outbox_events");
    }

    [Fact]
    public async Task An_app_login_with_a_forbidden_attribute_stops_startup_naming_it()
    {
        var owner = await postgres.CreateDatabaseAsync();
        string appUser;
        await using (var first = await new OrvanoAppFactory(owner).StartAsync(Cancel))
        {
            appUser = first.Services.GetRequiredService<DatabaseLogins>().AppUser;
        }

        await ExecuteAsync(postgres.SuperuserFor(owner), $"ALTER ROLE {appUser} CREATEDB", Cancel);

        await AssertFatalAsync(owner, "CREATEDB");
    }

    [Fact]
    public async Task An_owner_connection_string_with_no_password_stops_startup_naming_the_setting()
    {
        var owner = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Password = null }.ConnectionString;
        await using var factory = new OrvanoAppFactory(owner);

        var exception = Record.Exception(() => factory.CreateClient());

        var validation = Assert.IsType<OptionsValidationException>(Unwrap(exception));
        Assert.Contains("ConnectionStrings:orvano", validation.Message, StringComparison.Ordinal);
        Assert.Contains("Password", validation.Message, StringComparison.Ordinal);
    }

    public void Dispose() => Environment.ExitCode = 0;

    private static async Task AssertFatalAsync(string connectionString, string expectedInMessage)
    {
        Environment.ExitCode = 0;
        await using var factory = new OrvanoAppFactory(connectionString);
        var readiness = factory.Services.GetRequiredService<DatabaseReadiness>();

        await factory.WaitForStopAsync(Cancel);

        Assert.Equal(1, Environment.ExitCode);
        var critical = Assert.Single(factory.Logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains(expectedInMessage, critical.Exception?.ToString(), StringComparison.Ordinal);
        Assert.False(readiness.IsReady);
        Environment.ExitCode = 0;
    }

    private static Exception? Unwrap(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OptionsValidationException)
            {
                return current;
            }

            if (current is AggregateException aggregate && aggregate.InnerExceptions.OfType<OptionsValidationException>().FirstOrDefault() is { } inner)
            {
                return inner;
            }
        }

        return exception;
    }
}
