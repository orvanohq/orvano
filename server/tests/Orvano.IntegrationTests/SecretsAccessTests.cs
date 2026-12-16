using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.SecretsTestHelpers;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Who may touch <c>core.data_keys</c> (spec 0009, AC-11): the app login has full rights; no project role reaches it,
/// with rules or bypass access. The exempt list of the wall test is in <c>ProjectWallTests</c>, the source scan in
/// <c>SecretsAllowListTests</c>.
/// </summary>
public sealed class SecretsAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_app_login_has_full_rights_and_no_project_role_reaches_the_data_keys()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await ApiTestHost.Create(owner, Keys(OrvanoAppFactory.NewMasterKey())).StartAsync(Cancel);
        var app = factory.Services.GetRequiredService<DatabaseLogins>().AppConnectionString();
        var organization = await SeedOrganizationAsync(owner, Cancel);
        var project = await CreatedProjectAsync(factory.Services, organization, "Secretive", Cancel);
        await factory.ProtectAsync(SecretScope.ForProject(project), "a project secret");

        await ExecuteAsync(app, """
            SELECT count(*) FROM core.data_keys;
            UPDATE core.data_keys SET rewrapped_at = rewrapped_at;
            DELETE FROM core.data_keys WHERE false;
            """, Cancel);

        foreach (var access in new[] { TenantAccess.Rules, TenantAccess.Bypass })
        {
            foreach (var sql in new[] { "SELECT count(*) FROM core.data_keys", "DELETE FROM core.data_keys", "UPDATE core.data_keys SET master_key_id = master_key_id" })
            {
                await using var tx = await TenantDatabaseOf(factory.Services).BeginAsync(project, DatabaseId.DefaultOf(project), access, null, Cancel);
                await AssertPostgresErrorAsync("42501", async () =>
                {
                    await using var command = new NpgsqlCommand(sql, tx.Connection, tx.Transaction);
                    await command.ExecuteNonQueryAsync(Cancel);
                });
            }
        }

        Assert.Equal(1L, await ScalarAsync<long>(app, "SELECT count(*) FROM core.data_keys WHERE project_id = $1", Cancel, project.Value));
    }
}
