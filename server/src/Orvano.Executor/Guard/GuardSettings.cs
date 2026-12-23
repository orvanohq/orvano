using System.Text.RegularExpressions;
using Orvano.Wire.Functions;

namespace Orvano.Executor.Guard;

/// <summary>The settings of the <c>docker-guard</c> process (spec 0101, AC-12), under <c>Guard:</c>.</summary>
internal sealed partial class GuardSettings
{
    public const string Section = "Guard";

    /// <summary>The port the guard listens on, the same as the socket proxy's.</summary>
    public const int Port = 2375;

    /// <summary>The socket proxy the guard calls, an absolute <c>http</c> or <c>https</c> address (Compose <c>ORVANO_DOCKER_PROXY_URL</c>).</summary>
    public string Upstream { get; set; } = "http://docker-socket-proxy:2375";

    /// <summary>The host name of the executor: only its addresses may call the guard.</summary>
    public string ExecutorHost { get; set; } = "orvano-executor";

    /// <summary>The one container runtime let through beside <c>runc</c> and <c>runsc</c> (Compose <c>ORVANO_SANDBOX_RUNTIME</c>).</summary>
    public string Runtime { get; set; } = "runc";

    /// <summary>
    /// Comma separated exact image references the executor may pull (Compose <c>ORVANO_BUILD_BASE_IMAGES</c>, the
    /// executor's own <c>Builds:BaseImages</c>). Empty allows exactly the three runtime images in
    /// <see cref="RuntimeRegistry"/> at this release's version (spec 0102, AC-11).
    /// </summary>
    public string BaseImages { get; set; } = "";

    /// <summary>Where the runtime images come from (Compose <c>ORVANO_RUNTIME_REGISTRY</c>), as the executor has it.</summary>
    public string RuntimeRegistry { get; set; } = FunctionRuntimes.DefaultRegistry;

    /// <summary>Whether the executor may pull <paramref name="reference"/>: one of the allowed references, letter for letter.</summary>
    public bool AllowsPull(string reference) => Allowed.Contains(reference);

    private HashSet<string> Allowed => field ??=
        new(CommaList.Split(BaseImages) is { Count: > 0 } set ? set : FunctionRuntimes.References(RuntimeRegistry), StringComparer.Ordinal);

    /// <summary>What is wrong with the settings, each line naming its setting.</summary>
    public List<string> Problems()
    {
        var problems = new List<string>();
        if (!Uri.TryCreate(Upstream, UriKind.Absolute, out var upstream)
            || (upstream.Scheme != Uri.UriSchemeHttp && upstream.Scheme != Uri.UriSchemeHttps)
            || upstream.AbsolutePath != "/" || upstream.Query.Length > 0 || upstream.UserInfo.Length > 0)
        {
            problems.Add("The setting Guard:Upstream must be an absolute http or https address of the socket proxy, such as "
                + "http://docker-socket-proxy:2375 (Compose: ORVANO_DOCKER_PROXY_URL); a unix socket path is never allowed.");
        }

        if (Uri.CheckHostName(ExecutorHost) != UriHostNameType.Dns)
        {
            problems.Add("The setting Guard:ExecutorHost must be a host name such as orvano-executor.");
        }

        if (!RuntimeText().IsMatch(Runtime ?? ""))
        {
            problems.Add("The setting Guard:Runtime must be a Docker runtime name such as runc or runsc (Compose: ORVANO_SANDBOX_RUNTIME).");
        }

        if (!FunctionRuntimes.IsValidRegistry(RuntimeRegistry))
        {
            problems.Add("The setting Guard:RuntimeRegistry must be lowercase registry and path components such as ghcr.io/orvanohq, "
                + "with no port and no tag (Compose: ORVANO_RUNTIME_REGISTRY).");
        }

        if (!CommaList.Split(BaseImages).All(ImageReference.IsValid))
        {
            problems.Add("The setting Guard:BaseImages must hold exact image references such as node:22-alpine (Compose: ORVANO_BUILD_BASE_IMAGES).");
        }

        return problems;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_.-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RuntimeText();
}
