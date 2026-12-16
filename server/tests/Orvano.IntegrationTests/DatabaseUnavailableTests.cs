using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Projects.Provisioning;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// When Postgres does not answer at start, the process stays up and live, readiness stays 503, and the provisioner
/// and tenant transaction refuse to run. Once Postgres answers, startup finishes without a restart (spec 0005, AC-9).
/// The container is paused, not stopped, because a restarted container gets a new host port.
/// </summary>
public sealed class DatabaseUnavailableTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Startup_waits_for_postgres_and_finishes_without_a_restart()
    {
        // A short connect timeout keeps each attempt against the paused container quick.
        var owner = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Timeout = 2 }.ConnectionString;
        await postgres.Container.PauseAsync(Cancel);
        OrvanoAppFactory? factory = null;
        try
        {
            factory = new OrvanoAppFactory(owner);
            using var client = factory.CreateClient();

            await Task.Delay(TimeSpan.FromSeconds(3), Cancel);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz", Cancel)).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/readyz", Cancel)).StatusCode);
            Assert.Contains(factory.Logs.Entries, e => e.Message.StartsWith("Postgres is not reachable yet", StringComparison.Ordinal));

            await using (var scope = factory.Services.CreateAsyncScope())
            {
                await Assert.ThrowsAsync<DatabaseNotReadyException>(() =>
                    scope.ServiceProvider.GetRequiredService<ProjectProvisioner>().CreateAsync(OrganizationId.New(), "Early", Cancel));
            }

            await Assert.ThrowsAsync<DatabaseNotReadyException>(() =>
                TenantDatabaseOf(factory.Services).BeginAsync(ProjectId.New(), DatabaseId.DefaultOf(ProjectId.New()), TenantAccess.Rules, null, Cancel));
        }
        finally
        {
            await postgres.Container.UnpauseAsync(CancellationToken.None);
        }

        await factory.StartAsync(Cancel);
        using var after = factory.CreateClient();

        // The readiness check reuses a failed probe for a second and shows a change within 3 seconds at worst, so poll.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        var status = (await after.GetAsync("/readyz", Cancel)).StatusCode;
        while (status != HttpStatusCode.OK && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), Cancel);
            status = (await after.GetAsync("/readyz", Cancel)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, status);
        await factory.DisposeAsync();
    }
}
