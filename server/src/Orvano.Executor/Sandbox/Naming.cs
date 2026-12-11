using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// The names and labels of this executor's Docker objects (spec 0053, Data model). Every name starts with
/// <c>orvano-sb-&lt;instance&gt;-</c>, the only names the socket proxy lets the executor touch.
/// </summary>
internal sealed class Naming(IOptions<ExecutorSettings> options)
{
    public const string SandboxLabel = "orvano.sandbox";
    public const string InstanceLabel = "orvano.instance";
    public const string ProjectLabel = "orvano.project";

    public string Instance { get; } = options.Value.Sandbox.Instance;

    public string Prefix => $"orvano-sb-{Instance}-";

    public string Network(string projectId) => $"{Prefix}n-{projectId}";

    public string NewRun() => $"{Prefix}r-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";

    public string Build(string buildId) => $"{Prefix}b-{buildId}";

    public string ImageRepo(string projectId) => $"orvano-sb-img/{Instance}/{projectId}";

    public string Image(string projectId, string buildId) => $"{ImageRepo(projectId)}:{buildId}";

    /// <summary>The <c>sandbox_id</c> an invocation answers with: the name without the prefix.</summary>
    public string SandboxId(string containerName) =>
        containerName.StartsWith(Prefix, StringComparison.Ordinal) ? containerName[Prefix.Length..] : containerName;

    public Dictionary<string, string> Labels(string kind, string projectId) => new()
    {
        [SandboxLabel] = kind,
        [InstanceLabel] = Instance,
        [ProjectLabel] = projectId,
    };

    /// <summary>The label filter for everything this instance owns.</summary>
    public string InstanceFilter => $"{InstanceLabel}={Instance}";
}
