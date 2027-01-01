using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Database steps on a server that is not fresh: a restore where <c>template1</c> holds an operator's own table (spec
/// 0092, AC-15), the startup lock after a step that failed and a minimum pool size in the connection string (spec 0005).
/// </summary>
public sealed class DatabaseEdgeTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_recreated_database_is_empty_even_when_template1_holds_a_table()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var builder = new NpgsqlConnectionStringBuilder(owner);
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER ROLE \"{builder.Username}\" CREATEDB", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{builder.Database}\" OWNER TO \"{builder.Username}\"", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"GRANT pg_signal_backend TO \"{builder.Username}\"", Cancel);

        var template = new NpgsqlConnectionStringBuilder(postgres.SuperuserConnectionString) { Database = "template1", Pooling = false }.ConnectionString;
        await ExecuteAsync(template, "CREATE TABLE operator_notes (id int)", Cancel);
        try
        {
            var database = host.Services.GetRequiredService<BackupDatabase>();
            await database.RecreateAsync("postgres", Cancel);

            Assert.True(await database.IsEmptyAsync(Cancel));
        }
        finally
        {
            await ExecuteAsync(template, "DROP TABLE operator_notes", CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("ENCODING 'UTF8' LOCALE_PROVIDER libc LC_COLLATE 'C' LC_CTYPE 'C'")]
    [InlineData("ENCODING 'UTF8' LOCALE_PROVIDER builtin BUILTIN_LOCALE 'C.UTF-8' LC_COLLATE 'C' LC_CTYPE 'C'")]
    [InlineData("ENCODING 'UTF8' LOCALE_PROVIDER icu ICU_LOCALE 'de-DE' ICU_RULES '&a < b' LC_COLLATE 'C' LC_CTYPE 'C'")]
    [InlineData("ENCODING 'SQL_ASCII' LOCALE_PROVIDER libc LC_COLLATE 'C' LC_CTYPE 'C'")]
    public async Task A_recreated_database_keeps_its_encoding_and_locale(string options)
    {
        const string Read = "SELECT concat_ws('|', encoding, datlocprovider, datcollate, datctype, datlocale, daticurules) FROM pg_database WHERE datname = $1";
        var owner = await postgres.CreateDatabaseAsync();
        var builder = new NpgsqlConnectionStringBuilder(owner);
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER ROLE \"{builder.Username}\" CREATEDB", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"GRANT pg_signal_backend TO \"{builder.Username}\"", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"DROP DATABASE \"{builder.Database}\" WITH (FORCE)", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"CREATE DATABASE \"{builder.Database}\" OWNER \"{builder.Username}\" TEMPLATE template0 {options}", Cancel);
        var before = await ScalarAsync<string>(postgres.SuperuserConnectionString, Read, Cancel, builder.Database!);

        await host.Services.GetRequiredService<BackupDatabase>().RecreateAsync("postgres", Cancel);

        Assert.Equal(before, await ScalarAsync<string>(postgres.SuperuserConnectionString, Read, Cancel, builder.Database!));
    }

    [Fact]
    public async Task The_startup_lock_is_free_after_a_step_failed()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        var startup = host.Services.GetRequiredService<DatabaseStartup>();

        // A migration this version does not know: the path check refuses it while the lock is held.
        await ExecuteAsync(owner, "INSERT INTO core.__ef_migrations_history (migration_id, product_version) VALUES ('29991231235959_FromTheFuture', '10.0.0')", Cancel);
        await Assert.ThrowsAsync<MigrationPathException>(() => startup.RunAsync(Cancel));

        Assert.Equal(0L, await ScalarAsync<long>(postgres.SuperuserFor(owner),
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND ((classid::bigint << 32) | objid::bigint) = $1",
            Cancel, DatabaseStartup.LockKey));
    }

    [Fact]
    public async Task A_minimum_pool_size_over_the_owner_pools_own_maximum_starts_all_the_same()
    {
        var owner = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync()) { MinPoolSize = 5 }.ConnectionString;

        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_namespace WHERE nspname = 'core'", Cancel));
    }
}
