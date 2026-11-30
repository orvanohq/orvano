using System.Text.Json.Nodes;

namespace Orvano.IntegrationTests;

/// <summary>
/// One happy path call per operation of the committed contract (spec 0007, AC-14). A new endpoint adds its case here;
/// <c>ContractCaseTests</c> fails for an operation with no case and for a case whose operation is gone.
/// </summary>
public static class ContractCases
{
    /// <summary>The cases by operation ID. Each makes one real call through a checking client.</summary>
    public static IReadOnlyDictionary<string, Func<HttpClient, CancellationToken, Task<HttpResponseMessage>>> All { get; } =
        new Dictionary<string, Func<HttpClient, CancellationToken, Task<HttpResponseMessage>>>(StringComparer.Ordinal)
        {
            ["contract.get_errors"] = (client, ct) => client.GetAsync("/v1/contract/errors", ct),
            ["contract.get_events"] = (client, ct) => client.GetAsync("/v1/contract/events", ct),
            ["contract.get_openapi"] = (client, ct) => client.GetAsync("/v1/contract/openapi", ct),
        };

    /// <summary>The repo root: the first parent of the test's base folder that holds <c>Orvano.slnx</c>.</summary>
    public static string RepoRoot { get; } = FindRepoRoot();

    /// <summary>The operation IDs of the committed <c>contract/openapi.json</c>, sorted.</summary>
    public static IReadOnlyList<string> CommittedOperationIds()
    {
        var document = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot, "contract", "openapi.json")))!.AsObject();
        return [.. (document["paths"] as JsonObject ?? [])
            .SelectMany(path => path.Value as JsonObject ?? [])
            .Select(operation => operation.Value?["operationId"]?.GetValue<string>())
            .OfType<string>()
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>The coverage problems: operations with no case, and cases whose operation is gone.</summary>
    public static IReadOnlyList<string> Coverage(IEnumerable<string> operationIds, IEnumerable<string> cases)
    {
        var operations = operationIds.ToHashSet(StringComparer.Ordinal);
        var covered = cases.ToHashSet(StringComparer.Ordinal);
        return
        [
            .. operations.Where(o => !covered.Contains(o)).Order(StringComparer.Ordinal).Select(o => $"No contract case for '{o}'. Add one to ContractCases."),
            .. covered.Where(c => !operations.Contains(c)).Order(StringComparer.Ordinal).Select(c => $"The contract case for '{c}' is stale: the committed contract has no such operation."),
        ];
    }

    private static string FindRepoRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Orvano.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("No folder above the test's base folder holds Orvano.slnx.");
    }
}
