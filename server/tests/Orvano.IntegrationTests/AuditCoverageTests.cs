using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Events;

namespace Orvano.IntegrationTests;

/// <summary>
/// The audit coverage check every test host runs when it is disposed (spec 0014, AC-10). Each test uses a database of
/// its own, so the check sees only what that test wrote.
/// </summary>
public sealed class AuditCoverageTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly EventDefinition<ProbeNote> ThingMade = new("thing.made", "A thing was made", "Sent by the audit coverage tests.", PipelineProbeJson.Default.ProbeNote);

    private static readonly EventDefinition<ProbeNote> Planted = new("x.y", "A planted event", "Sent by the audit coverage tests.", PipelineProbeJson.Default.ProbeNote);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_product_event_with_no_audit_row_fails_the_host_on_dispose_and_names_its_type()
    {
        var host = await StartAsync(await postgres.CreateDatabaseAsync());
        await WriteAsync(host, ThingMade, audit: false);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.DisposeAsync());
        Assert.Contains("thing.made", failure.Message, StringComparison.Ordinal);
        Assert.Contains("AuditCoverage.Skip", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_event_with_its_audit_row_a_probe_type_and_a_planted_test_type_pass()
    {
        await using var host = await StartAsync(await postgres.CreateDatabaseAsync());
        await WriteAsync(host, ThingMade, audit: true);
        await WriteAsync(host, PipelineProbes.Noted, audit: false);
        await WriteAsync(host, Planted, audit: false);
    }

    [Fact]
    public async Task Skip_turns_the_check_off_and_needs_a_reason()
    {
        await using var host = await StartAsync(await postgres.CreateDatabaseAsync());
        Assert.ThrowsAny<ArgumentException>(() => AuditCoverage.Skip(host, " "));
        await WriteAsync(host, ThingMade, audit: false);
        AuditCoverage.Skip(host, "This test writes an event with no audit row on purpose.");
    }

    [Fact]
    public async Task An_unmatched_event_an_earlier_host_left_on_the_database_does_not_fail_a_later_host()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using (var first = await StartAsync(owner))
        {
            await WriteAsync(first, ThingMade, audit: false);
            AuditCoverage.Skip(first, "Leaves an unmatched event behind for the next host.");
        }

        await using var second = await StartAsync(owner);
        await WriteAsync(second, ThingMade, audit: true);
    }

    private static Task<OrvanoAppFactory> StartAsync(string owner) =>
        new OrvanoAppFactory(owner, configureServices: services => services.AddEvents(ThingMade, Planted, PipelineProbes.Noted)).StartAsync(Cancel);

    private static async Task WriteAsync(OrvanoAppFactory host, EventDefinition<ProbeNote> definition, bool audit)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        var now = TimeProvider.System.GetUtcNow();
        await scope.ServiceProvider.GetRequiredService<IOutboxWriter>().WriteAsync(connection, transaction, definition, null, null, null, new ProbeNote("n"), now, Cancel);
        if (audit)
        {
            await scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(connection, transaction, new AuditEntry(definition.Type, "thing", null, null, null, null, now), Cancel);
        }

        await transaction.CommitAsync(Cancel);
    }
}
