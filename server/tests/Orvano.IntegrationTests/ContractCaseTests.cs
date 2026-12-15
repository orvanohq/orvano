using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Executor;

namespace Orvano.IntegrationTests;

/// <summary>Every operation of the committed contract has a contract case that passes (spec 0007, AC-14).</summary>
public sealed class ContractCaseTests(PostgresFixture postgres, OidcStubFixture oidc, GitHubStubFixture github)
    : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>, IClassFixture<GitHubStubFixture>
{
    public static TheoryData<string> Operations => [.. ContractCases.CommittedOperationIds()];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Each_operation_has_a_case_that_answers_2xx_and_passes_the_check(string operationId)
    {
        Assert.True(ContractCases.All.TryGetValue(operationId, out var call), $"No contract case for '{operationId}'. Add one to ContractCases.");
        // Spec 0060: a fake executor, so a deployment case can run its build job to success.
        // Spec 0066: only the GitHub operations get the stub's settings, which need a loopback public URL (spec 0087 adds the site link and alias ones).
        var more = operationId.StartsWith("github_", StringComparison.Ordinal) || operationId.StartsWith("function_github_", StringComparison.Ordinal)
            || operationId.StartsWith("site_github_", StringComparison.Ordinal) || operationId == "site_alias.list"
            ? GitHubStub.Settings(github.Stub)
            : null;
        await using var host = await new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: AuthTestSupport.Settings(OAuthTestSupport.Settings(oidc.Stub, more)),
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IExecutorClient>(new FakeExecutor()))).StartAsync(Cancel);
        using var client = host.Client();

        using var response = await call(new ContractCaseContext(host, client, oidc.Stub, github.Stub), Cancel);

        // realtime.connect answers 101, the WebSocket upgrade (spec 0042).
        Assert.True(response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.SwitchingProtocols, $"{operationId} answered {(int)response.StatusCode}.");
    }

    [Fact]
    public void Every_case_matches_an_operation_and_every_operation_has_a_case() =>
        Assert.Empty(ContractCases.Coverage(ContractCases.CommittedOperationIds(), ContractCases.All.Keys));

    [Fact]
    public void A_missing_case_and_a_stale_case_are_reported()
    {
        var operations = ContractCases.CommittedOperationIds();
        var missing = operations[^1];

        Assert.Equal([$"No contract case for '{missing}'. Add one to ContractCases."], ContractCases.Coverage(operations, ContractCases.All.Keys.Where(k => k != missing)));
        Assert.Equal(["The contract case for 'ghost.get' is stale: the committed contract has no such operation."], ContractCases.Coverage(operations, [.. ContractCases.All.Keys, "ghost.get"]));
    }
}
