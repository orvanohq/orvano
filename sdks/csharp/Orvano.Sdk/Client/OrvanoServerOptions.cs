namespace Orvano.Sdk;

/// <summary>
/// The options of <see cref="OrvanoServer"/> (spec 0073, AC-5): where Orvano is, the project, and exactly one of a
/// server key and an agent token. Keep the key or token in a secret store, never in code or an app.
/// </summary>
public sealed record OrvanoServerOptions
{
    /// <summary>The Orvano server, such as <c>https://orvano.example.com</c>.</summary>
    public required Uri Url { get; init; }

    /// <summary>The project every project call names, such as <c>prj_01j...</c>.</summary>
    public required string Project { get; init; }

    /// <summary>A server key (<c>ork_...</c>). Set this or <see cref="AgentToken"/>, not both.</summary>
    public string? ApiKey { get; init; }

    /// <summary>An agent token (<c>ora_...</c>) a person issued for this project. Set this or <see cref="ApiKey"/>, not both.</summary>
    public string? AgentToken { get; init; }

    /// <summary>
    /// The <see cref="System.Net.Http.HttpClient"/> to send with, such as one from <c>IHttpClientFactory</c>. The SDK
    /// never disposes it. Leave it out and the SDK makes its own, which follows no redirect.
    /// </summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>How long one attempt may take, up to about 49.7 days. Default 30 seconds.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Attempts of a safe call in all, 1 to 10. Default 3.</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>Allow plain <c>http</c> for a host that is not loopback. Only for a private network you trust.</summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>The options without the key or token.</summary>
    public override string ToString() =>
        $"OrvanoServerOptions {{ Url = {Url}, Project = {Project}, Credential = {(ApiKey is not null ? "server key" : AgentToken is not null ? "agent token" : "none")} }}";
}
