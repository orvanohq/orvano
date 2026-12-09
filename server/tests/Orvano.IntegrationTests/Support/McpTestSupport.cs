using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the MCP server tests (spec 0035): a real MCP client over the in memory host.</summary>
public static class McpTestSupport
{
    /// <summary>
    /// Connects the official C# MCP client to <c>/mcp</c> of <paramref name="host"/> with <paramref name="token"/> as its
    /// bearer, in Streamable HTTP mode. The client runs its <c>server/discover</c> handshake before it answers.
    /// </summary>
    public static async Task<McpClient> McpAsync(this OrvanoAppFactory host, string? token, CancellationToken cancellationToken,
        IDictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        var all = new Dictionary<string, string>(headers ?? new Dictionary<string, string>());
        if (token is not null)
        {
            all["Authorization"] = "Bearer " + token;
        }

        var http = host.Client();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = all,
            Name = "orvano-tests",
        }, http, loggerFactory: null, ownsHttpClient: true);
        // The client first probes with server/discover and, by default, gives up on the probe after 5 seconds and falls
        // back to initialize: a guard for servers that drop unknown methods. Orvano answers server/discover, so the probe
        // is bounded only by the 60 second connect budget. Under a loaded CI runner the first answer can take over
        // 5 seconds, and the in memory test server turns the probe's abort into a 499 answer (a real socket would
        // surface a cancellation), which the client does not fall back from.
        var options = new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "orvano-tests", Version = "1.0.0" },
            DiscoverProbeTimeout = Timeout.InfiniteTimeSpan,
        };
        return await McpClient.CreateAsync(transport, options, loggerFactory: null, cancellationToken);
    }

    /// <summary>The structured result of a tool call as JSON.</summary>
    public static System.Text.Json.JsonElement Structured(this CallToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.StructuredContent ?? throw new InvalidOperationException("The tool answered no structured content.");
    }

    /// <summary>The text block of a tool result.</summary>
    public static string Text(this CallToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }
}

/// <summary>Raw requests to <c>/mcp</c>, for the tests that check what the gate answers before the SDK reads anything.</summary>
public static class McpRaw
{
    /// <summary>The body of an <c>initialize</c> request.</summary>
    public const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"raw","version":"1"}}}""";

    /// <summary>A <c>POST /mcp</c> with the headers a Streamable HTTP client sends, and <paramref name="bearer"/> when given.</summary>
    public static HttpRequestMessage Post(string? bearer, string body = Initialize, string? origin = null, string? scheme = "Bearer")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        if (bearer is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"{scheme} {bearer}");
        }

        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        return request;
    }
}
