using System.Text.Json.Serialization;

namespace Orvano.Wire.Api;

/// <summary>Who may call an endpoint, and which SDKs carry it. Every <c>/v1</c> endpoint has exactly one.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiSurface>))]
public enum ApiSurface
{
    /// <summary>Callable with a user token, an API key or an agent token. In the client and server SDKs.</summary>
    [JsonStringEnumMemberName("client")]
    Client,

    /// <summary>Callable with an API key or an agent token. In the server SDKs only.</summary>
    [JsonStringEnumMemberName("server")]
    Server,

    /// <summary>Callable with an account session, a CLI login or an agent token. Console, CLI and MCP only.</summary>
    [JsonStringEnumMemberName("management")]
    Management,
}
