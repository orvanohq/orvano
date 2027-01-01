using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Database;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CliTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// A lookup the database refuses for good (spec 0010, amended 2026-12-31): the request answers <c>503</c> like an outage,
/// and the log says Error, since waiting does not fix it. The other credential kinds assert it beside their own refusals.
/// </summary>
public sealed class CredentialLookupLogTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_lookup_the_database_refuses_for_good_answers_503_and_logs_an_error()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var login = await client.CliLoginAsync(admin, Cancel);
        var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;
        var superuser = postgres.SuperuserFor(owner);

        await ExecuteAsync(superuser, $"REVOKE SELECT ON projects.projects FROM \"{app}\"", Cancel);
        await RefusedAsync(InProject(HttpMethod.Get, "/v1/api_keys", admin, project), "A project could not be checked");

        await ExecuteAsync(superuser, $"REVOKE SELECT ON auth.account_sessions FROM \"{app}\"", Cancel);
        await RefusedAsync(Request(HttpMethod.Get, "/v1/account/session", admin), "A session could not be checked");
        await RefusedAsync(WithCli(HttpMethod.Get, "/v1/account/session", login.Token), "A CLI login could not be checked");

        async Task RefusedAsync(HttpRequestMessage request, string message)
        {
            using var response = await client.SendAsync(request, Cancel);
            await ApiTestHost.ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service.unavailable");
            Assert.Equal(LogLevel.Error, Assert.Single(host.Logs.Entries, e => e.Message.StartsWith(message, StringComparison.Ordinal)).Level);
        }
    }
}
