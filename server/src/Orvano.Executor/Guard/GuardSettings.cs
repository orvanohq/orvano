using System.Text.RegularExpressions;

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

        return problems;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_.-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RuntimeText();
}
