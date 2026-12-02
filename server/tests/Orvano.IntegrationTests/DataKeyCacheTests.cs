using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.SecretsTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The data key cache on a real host (spec 0009, AC-12): a warm cache sends no SQL, a TTL of zero reads every time.
/// The lease, TTL, size and zeroing rules are unit tests (<c>SecretsUnitTests</c>). Npgsql logs each command it runs
/// at <c>Debug</c> under <c>Npgsql.Command</c>, with its SQL. These tests count the commands that touch
/// <c>core.data_keys</c>, since the host's own background services (the origin refresh, the setup check, the idempotency
/// sweep) send SQL of their own once the database is ready, at times no test controls.
/// </summary>
public sealed class DataKeyCacheTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static int Commands(OrvanoAppFactory host) =>
        host.Logs.Entries.Count(e => e.Category.StartsWith("Npgsql.Command", StringComparison.Ordinal) && e.Message.Contains("core.data_keys", StringComparison.Ordinal));

    private async Task<OrvanoAppFactory> HostAsync(bool cache)
    {
        var settings = Keys(OrvanoAppFactory.NewMasterKey(), cache: cache);
        settings["Logging:LogLevel:Npgsql"] = "Debug";
        return await ApiTestHost.Create(await postgres.CreateDatabaseAsync(), settings).StartAsync(Cancel);
    }

    [Fact]
    public async Task With_a_warm_cache_protect_and_unprotect_send_no_sql()
    {
        await using var host = await HostAsync(cache: true);
        var scope = SecretScope.ForProject(ProjectId.New());
        var bytes = await host.ProtectAsync(scope, "warm");
        var before = Commands(host);

        var again = await host.ProtectAsync(scope, "warm again");
        Assert.Equal("warm", await host.UnprotectAsync(scope, bytes));
        Assert.Equal("warm again", await host.UnprotectAsync(scope, again));

        Assert.Equal(before, Commands(host));
    }

    [Fact]
    public async Task With_a_ttl_of_zero_every_call_reads_the_row()
    {
        await using var host = await HostAsync(cache: false);
        var scope = SecretScope.ForProject(ProjectId.New());
        var bytes = await host.ProtectAsync(scope, "cold");
        var before = Commands(host);

        Assert.Equal("cold", await host.UnprotectAsync(scope, bytes));
        var afterUnprotect = Commands(host);
        await host.ProtectAsync(scope, "cold again");

        Assert.True(afterUnprotect > before, "An unprotect with the cache off must read the row.");
        Assert.True(Commands(host) > afterUnprotect, "A protect with the cache off must read the row.");
    }
}
