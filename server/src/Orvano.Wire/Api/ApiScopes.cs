namespace Orvano.Wire.Api;

/// <summary>
/// The eighteen scopes an API key may hold (spec 0013, "The scope list"): <c>read</c> and <c>write</c> for each service,
/// <see cref="AuthForwardClientIp"/> (spec 0026) and <see cref="LogsRead"/> (spec 0067). A scope is its exact text, and <c>write</c> does not include
/// <c>read</c>. Every <c>client</c> and <c>server</c> endpoint names the one scope it needs.
/// </summary>
public static class ApiScopes
{
    /// <summary>Read users, their labels and their sessions.</summary>
    public const string AuthRead = "auth.read";

    /// <summary>Create, change, block and delete users, set labels, end sessions.</summary>
    public const string AuthWrite = "auth.write";

    /// <summary>
    /// Vouch for the end user's address with <c>Orvano-Forwarding-Key</c> and <c>Orvano-Client-Ip</c> (spec 0026). No
    /// endpoint requires it, and a key that holds it holds no other scope.
    /// </summary>
    public const string AuthForwardClientIp = "auth.forward_client_ip";

    /// <summary>Read rows.</summary>
    public const string DatabaseRead = "database.read";

    /// <summary>Insert, change and delete rows, and run server transactions.</summary>
    public const string DatabaseWrite = "database.write";

    /// <summary>Read the delivery log and topics.</summary>
    public const string EmailRead = "email.read";

    /// <summary>Send or schedule email, change topic subscriptions.</summary>
    public const string EmailWrite = "email.write";

    /// <summary>Read functions, runs and logs.</summary>
    public const string FunctionsRead = "functions.read";

    /// <summary>Call a function.</summary>
    public const string FunctionsWrite = "functions.write";

    /// <summary>Read the project's log stream: its requests and its functions' output (spec 0067). Opens no endpoint to a key today.</summary>
    public const string LogsRead = "logs.read";

    /// <summary>Subscribe to channels.</summary>
    public const string RealtimeRead = "realtime.read";

    /// <summary>Broadcast and set presence.</summary>
    public const string RealtimeWrite = "realtime.write";

    /// <summary>Read sites and deployments.</summary>
    public const string SitesRead = "sites.read";

    /// <summary>Deploy and promote.</summary>
    public const string SitesWrite = "sites.write";

    /// <summary>List and download files, make signed links.</summary>
    public const string StorageRead = "storage.read";

    /// <summary>Upload, replace and delete files.</summary>
    public const string StorageWrite = "storage.write";

    /// <summary>Read webhooks and their delivery log.</summary>
    public const string WebhooksRead = "webhooks.read";

    /// <summary>Change webhooks, replay a delivery.</summary>
    public const string WebhooksWrite = "webhooks.write";

    /// <summary>Every scope, in list order: the order a key stores its scopes in.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        AuthRead, AuthWrite, AuthForwardClientIp, DatabaseRead, DatabaseWrite, EmailRead, EmailWrite, FunctionsRead, FunctionsWrite,
        LogsRead, RealtimeRead, RealtimeWrite, SitesRead, SitesWrite, StorageRead, StorageWrite, WebhooksRead, WebhooksWrite,
    ];

    /// <summary>Whether <paramref name="scope"/> is one of <see cref="All"/>, compared exactly.</summary>
    public static bool IsKnown(string? scope) => scope is not null && All.Contains(scope, StringComparer.Ordinal);

    /// <summary>Whether <paramref name="scope"/> is a <c>read</c> scope.</summary>
    public static bool IsRead(string scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.EndsWith(".read", StringComparison.Ordinal);
    }
}
