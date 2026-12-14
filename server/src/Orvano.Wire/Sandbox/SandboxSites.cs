using System.Text;

namespace Orvano.Wire.Sandbox;

/// <summary>
/// The limits of a site request (spec 0082, AC-9). The executor checks each against its own bounds and answers
/// <c>422</c> <c>sandbox.limit_out_of_range</c> when one is outside them.
/// </summary>
/// <param name="MemoryMb">Memory of each instance, in megabytes.</param>
/// <param name="Cpus">CPU share of each instance.</param>
/// <param name="TimeoutMs">How long the instance may take to send the answer's status and headers (1,000 to 300,000).</param>
/// <param name="MaxDurationMs">How long the whole answer may take, from <paramref name="TimeoutMs"/> to <c>Sandbox:MaxSiteDuration</c>.</param>
/// <param name="Instances">How many instances the warm key may hold at once.</param>
/// <param name="RequestsPerInstance">How many requests one instance serves at once.</param>
/// <param name="MaxBodyBytes">The request body cap, up to <c>Sandbox:MaxSiteBodyBytes</c>.</param>
public sealed record SandboxSiteLimits(int MemoryMb, double Cpus, int TimeoutMs, int MaxDurationMs, int Instances, int RequestsPerInstance, long MaxBodyBytes);

/// <summary>One header, kept as a pair so repeated names (several <c>Set-Cookie</c>) stay apart.</summary>
/// <param name="Name">The header name.</param>
/// <param name="Value">The header value.</param>
public sealed record SandboxHeader(string Name, string Value)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Name = ").Append(Name).Append(", [redacted]");
        return true;
    }
}

/// <summary>The request a site request forwards to an instance; the body travels as the call's own body.</summary>
/// <param name="Method">The HTTP method, any token but <c>CONNECT</c> and <c>TRACE</c>.</param>
/// <param name="Path">The raw path, starting with <c>/</c>.</param>
/// <param name="Query">The raw query without its <c>?</c>, or null.</param>
/// <param name="Host">The <c>Host</c> the instance sees.</param>
/// <param name="Headers">The request headers, with no hop by hop, framing or <c>Host</c> header.</param>
public sealed record SandboxSiteHttp(string Method, string Path, string? Query, string Host, IReadOnlyList<SandboxHeader> Headers)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Method = ").Append(Method).Append(", [redacted]");
        return true;
    }
}

/// <summary>
/// One request to a site's instances (<c>POST /v1/sandbox/site_requests</c>, spec 0082, AC-9), sent base64url JSON in the
/// <see cref="SandboxSiteRequests.SpecHeader"/> header.
/// </summary>
/// <param name="ProjectId">The project, <c>prj_</c> ID text; the image must belong to it.</param>
/// <param name="ImageId">The deployment's <c>sha256:</c> image ID.</param>
/// <param name="Key">The address the request came to: <c>&lt;deployment ID&gt;:&lt;production|preview&gt;</c>.</param>
/// <param name="Limits">The instance limits.</param>
/// <param name="Env">The instance's environment, or null.</param>
/// <param name="Request">The HTTP request to forward.</param>
/// <remarks>It prints redacted: <c>env</c> holds secrets and <c>request</c> a visitor's headers.</remarks>
public sealed record SandboxSiteRequest(
    string ProjectId,
    string ImageId,
    string Key,
    SandboxSiteLimits Limits,
    IReadOnlyDictionary<string, string>? Env,
    SandboxSiteHttp Request)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("ProjectId = ").Append(ProjectId).Append(", ImageId = ").Append(ImageId).Append(", Key = ").Append(Key)
            .Append(", Limits = ").Append(Limits).Append(", Env = [redacted], Request = [redacted]");
        return true;
    }
}

/// <summary>The first line of a site request's answer: the instance's status and headers.</summary>
/// <param name="Status">The instance's status, 200 to 599.</param>
/// <param name="Headers">The instance's headers less the hop by hop list.</param>
/// <param name="ColdStart">Whether this request started its instance or waited for it to start.</param>
/// <param name="SandboxId">The instance that answers (<c>r-</c> and 12 hex characters).</param>
public sealed record SandboxSiteHead(int Status, IReadOnlyList<SandboxHeader> Headers, bool ColdStart, string SandboxId);

/// <summary>One line of a site instance's output or lifecycle (spec 0082, AC-12). Never logged by the executor or orvano.</summary>
/// <param name="At">When the line was written.</param>
/// <param name="ProjectId">The instance's project.</param>
/// <param name="Key">The instance's site request key (deployment and environment).</param>
/// <param name="SandboxId">The instance.</param>
/// <param name="Stream"><c>stdout</c>, <c>stderr</c>, <c>started</c> or <c>stopped</c>.</param>
/// <param name="Line">The text, at most <c>Sandbox:MaxLogLineBytes</c> of UTF-8.</param>
/// <param name="Reason">For <c>stopped</c>: <c>idle</c>, <c>evicted</c>, <c>drained</c>, <c>crashed</c>, <c>out_of_memory</c>, <c>unresponsive</c> or <c>purged</c>.</param>
public sealed record SandboxSiteLogLine(DateTimeOffset At, string ProjectId, string Key, string SandboxId, string Stream, string Line, string? Reason = null)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("ProjectId = ").Append(ProjectId).Append(", Key = ").Append(Key).Append(", Stream = ").Append(Stream).Append(", [redacted]");
        return true;
    }
}

/// <summary>How many lines of one project the buffer dropped since the last drain.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Count">The lines dropped.</param>
public sealed record SandboxSiteLogDrop(string ProjectId, long Count);

/// <summary>The answer to <c>POST /v1/sandbox/site_logs/drain</c>: lines oldest first, and the drops.</summary>
/// <param name="Lines">Up to 1,000 lines, removed from the buffer.</param>
/// <param name="Dropped">Lines dropped per project since the last drain.</param>
public sealed record SandboxSiteLogs(IReadOnlyList<SandboxSiteLogLine> Lines, IReadOnlyList<SandboxSiteLogDrop> Dropped);

/// <summary>The names the site request route shares between <c>orvano</c> and the executor (spec 0082, AC-9).</summary>
public static class SandboxSiteRequests
{
    /// <summary>The request header that carries the base64url JSON <see cref="SandboxSiteRequest"/>.</summary>
    public const string SpecHeader = "Orvano-Sandbox-Site";

    /// <summary>The answer's content type: one JSON head line, then the body bytes.</summary>
    public const string StreamContentType = "application/vnd.orvano.site-stream";

    /// <summary>The most lines one drain answers.</summary>
    public const int MaxDrainLines = 1000;
}
