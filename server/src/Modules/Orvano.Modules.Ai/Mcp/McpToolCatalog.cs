using Orvano.Infrastructure.Api.Contract;
using Orvano.Wire.Mcp;

namespace Orvano.Modules.Ai.Mcp;

/// <summary>
/// The tools, derived once from the served contract with <see cref="McpTools.FromContract"/> (spec 0035, AC-4). The
/// contract lint refuses a bad mark at build time, so the derivation cannot fail on a contract that exported.
/// </summary>
internal sealed class McpToolCatalog(IContractDocument contract)
{
    private readonly Lazy<Task<IReadOnlyDictionary<string, McpToolShape>>> _tools = new(async () =>
        McpTools.FromContract(await contract.GetOpenApiAsync().ConfigureAwait(false)).ToDictionary(t => t.Name, StringComparer.Ordinal));

    /// <summary>Every tool by name.</summary>
    public Task<IReadOnlyDictionary<string, McpToolShape>> GetAsync() => _tools.Value;
}
