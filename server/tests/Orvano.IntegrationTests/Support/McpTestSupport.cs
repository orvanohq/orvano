using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the MCP server tests (spec 0035): a real MCP client over the in memory host.</summary>
public static class McpTestSupport
{
    /// <summary>
    /// Connects the official C# MCP client to <c>/mcp</c> of <paramref name="host"/> with <paramref name="token"/> as its
    /// bearer, in Streamable HTTP mode. The client runs <c>initialize</c> before it answers.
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
        return await McpClient.CreateAsync(transport, new McpClientOptions { ClientInfo = new Implementation { Name = "orvano-tests", Version = "1.0.0" } },
            loggerFactory: null, cancellationToken);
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
