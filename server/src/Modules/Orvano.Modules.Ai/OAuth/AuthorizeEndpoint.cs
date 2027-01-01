using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// <c>GET /oauth/authorize</c> (spec 0063, AC-8, AC-9). Steps 1 to 6 refuse with a console error (a <c>302</c> to
/// <c>/console/authorize/#error=…</c>, never to the client); from step 7 a refusal goes back to the checked redirect URI
/// with <c>error</c>, <c>state</c> and <c>iss</c>. A request that passes is stored and bound to this browser by
/// <see cref="AgentAuthCookie"/>.
/// </summary>
internal static partial class AuthorizeEndpoint
{
    public const string ConsolePath = "/console/authorize/";
    public const int MaxStateLength = 2_048;
    public const int MaxScopeLength = 1_024;
    public const int MaxUserAgentLength = 512;

    public static async Task HandleAsync(HttpContext context, NpgsqlDataSource database, ClientMetadataFetcher fetcher, PublicUrl publicUrl, ConsoleHost hosts,
        IOptionsMonitor<AiOptions> options, AiMetrics metrics, TimeProvider time, ILogger<AuthorizeEndpointLog> logger)
    {
        if (!await OAuthEndpoints.StartAsync(context, cors: false).ConfigureAwait(false))
        {
            return;
        }

        OAuthJson.NoStore(context.Response);

        // Spec 0105, AC-10: the consent page and the cookie that binds the request to this browser live on the console's own
        // host, so the browser goes there first, with the query as it was sent. Nothing is read or written here.
        if (hosts.Of(context) is HostKind.Api)
        {
            context.Response.Redirect(publicUrl.ConsoleOrigin + OAuthEndpoints.AuthorizePath + context.Request.QueryString.ToUriComponent());
            return;
        }

        try
        {
            await AuthorizeAsync(context, database, fetcher, publicUrl, options.CurrentValue.OAuth, metrics, time, logger).ConfigureAwait(false);
        }
        catch (Exception exception) when (OAuthEndpoints.IsOutage(exception))
        {
            Console(context, publicUrl, "temporarily_unavailable");
        }
    }

    private static async Task AuthorizeAsync(HttpContext context, NpgsqlDataSource database, ClientMetadataFetcher fetcher, PublicUrl publicUrl, OAuthOptions settings,
        AiMetrics metrics, TimeProvider time, ILogger logger)
    {
        // The API address: the issuer and the resource. The browser is sent to the console address (spec 0105).
        var origin = publicUrl.Origin;

        // (1) HTTPS.
        if (!HttpsGuard.Allows(context.Request))
        {
            Refused(context, metrics, publicUrl, "https_required");
            return;
        }

        // (2) Every parameter at most once, and no request objects.
        var query = context.Request.Query;
        if (query.Any(p => p.Value.Count > 1) || query.ContainsKey("request") || query.ContainsKey("request_uri"))
        {
            Refused(context, metrics, publicUrl, "invalid_request");
            return;
        }

        string? Get(string name) => query.TryGetValue(name, out var value) ? value.ToString() : null;

        // (3) A registered client, or the form of a metadata document URL.
        var clientId = Get("client_id");
        var caller = context.Features.Get<RequestContextFeature>()?.ClientIp ?? context.Connection.RemoteIpAddress;
        OAuthClient? client = null;
        var isMetadata = ClientMetadataFetcher.IsMetadataUrl(clientId, settings.AllowLocalClientMetadata);
        if (!isMetadata)
        {
            if (clientId is not null && OAuthClientId.TryParse(clientId, null, out _))
            {
                client = await OAuthClients.FindAsync(database, clientId, context.RequestAborted).ConfigureAwait(false);
            }

            if (client is not { Kind: OAuthClientKinds.Registered })
            {
                Refused(context, metrics, publicUrl, "invalid_client");
                return;
            }
        }

        // (4) The redirect URI's form.
        var redirectUri = Get("redirect_uri");
        if (!RedirectUris.IsValid(redirectUri))
        {
            Refused(context, metrics, publicUrl, "invalid_redirect_uri");
            return;
        }

        // (5) A registered client's URIs.
        if (client is not null && !RedirectUris.AnyMatches(redirectUri!, client.RedirectUris))
        {
            Refused(context, metrics, publicUrl, "invalid_redirect_uri");
            return;
        }

        // (6) A metadata document client: the cached document or a fetch, then the match.
        if (isMetadata)
        {
            var (outcome, found) = await fetcher.GetAsync(clientId!, caller, context.RequestAborted).ConfigureAwait(false);
            if (found is null)
            {
                Refused(context, metrics, publicUrl, outcome == MetadataOutcome.Limited ? "temporarily_unavailable" : "client_metadata_unavailable");
                return;
            }

            if (!RedirectUris.AnyMatches(redirectUri!, found.RedirectUris))
            {
                Refused(context, metrics, publicUrl, "invalid_redirect_uri");
                return;
            }

            client = found;
        }

        // From here the redirect URI is checked: refusals go back to the client, with state (when valid) and iss.
        var state = Get("state");
        var stateValid = state is null || IsValidState(state);
        var sentState = stateValid ? state : null;

        // (7) The response type.
        if (Get("response_type") != "code")
        {
            Back(context, metrics, redirectUri!, origin, sentState, "unsupported_response_type", "Only response_type=code is supported.");
            return;
        }

        // (8) PKCE with S256 only.
        var challenge = Get("code_challenge");
        if (!OAuthSecrets.IsPkceValue(challenge) || Get("code_challenge_method") != "S256")
        {
            Back(context, metrics, redirectUri!, origin, sentState, "invalid_request", "PKCE is required: send code_challenge with code_challenge_method=S256.");
            return;
        }

        // (9) The state's form.
        if (!stateValid)
        {
            Back(context, metrics, redirectUri!, origin, null, "invalid_request", "state must be 1 to 2048 visible ASCII characters.");
            return;
        }

        // (10) The scopes: unknown values dropped, repeats removed, in AgentScopes.All order.
        var scope = Get("scope");
        if (scope is { Length: > MaxScopeLength })
        {
            Back(context, metrics, redirectUri!, origin, sentState, "invalid_scope", $"scope is longer than {MaxScopeLength} characters.");
            return;
        }

        var asked = (scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<string> scopes = [.. AgentScopes.All.Where(asked.Contains)];

        // (11) The resource: this server's MCP endpoint.
        var resource = origin + ApiPaths.Mcp;
        if (Get("resource") is { } sentResource && !ResourceMatches(sentResource, origin))
        {
            Back(context, metrics, redirectUri!, origin, sentState, "invalid_target", "resource must be this server's MCP endpoint.");
            return;
        }

        // (12) The pending limits, then the request and the cookie.
        var userAgent = context.Request.Headers[HeaderNames.UserAgent].ToString();
        var request = new NewOAuthRequest(client!.Id, redirectUri!, challenge!, state, scopes, resource, caller,
            userAgent.Length == 0 ? null : userAgent.Length > MaxUserAgentLength ? userAgent[..MaxUserAgentLength] : userAgent);
        string? handle;
        try
        {
            handle = await OAuthRequestStore.InsertAsync(database, request, settings.MaxPendingPerAddress, settings.MaxPending, time.GetUtcNow(),
                settings.RequestLifetime, context.RequestAborted).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // The cap or the trim deleted the client after step 3 read it, so it is unknown now.
            Refused(context, metrics, publicUrl, "invalid_client");
            return;
        }

        if (handle is null)
        {
            Back(context, metrics, redirectUri!, origin, sentState, "temporarily_unavailable", "Too many sign ins are waiting from this address. Try again later.");
            return;
        }

        AgentAuthCookie.Set(context.Response, handle, settings.RequestLifetime);
        metrics.OAuthAuthorization("started");
        LogStarted(logger, client.Id);
        context.Response.Redirect(publicUrl.Console(ConsolePath));
    }

    /// <summary>The <c>state</c> rule of step 9: 1 to 2,048 characters from <c>0x21</c> to <c>0x7E</c>.</summary>
    public static bool IsValidState(string state) => state.Length is >= 1 and <= MaxStateLength && state.All(c => c is >= '!' and <= '~');

    /// <summary>Whether a sent <c>resource</c> names this server's MCP endpoint (step 11), scheme and host compared ignoring case.</summary>
    public static bool ResourceMatches(string sent, string origin)
    {
        foreach (var form in (string[])[origin, origin + "/", origin + ApiPaths.Mcp, origin + ApiPaths.Mcp + "/"])
        {
            if (sent.Length == form.Length && string.Equals(sent[..origin.Length], origin, StringComparison.OrdinalIgnoreCase)
                && string.Equals(sent[origin.Length..], form[origin.Length..], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void Refused(HttpContext context, AiMetrics metrics, PublicUrl publicUrl, string code)
    {
        metrics.OAuthAuthorization("refused");
        Console(context, publicUrl, code);
    }

    private static void Console(HttpContext context, PublicUrl publicUrl, string code) =>
        context.Response.Redirect(publicUrl.Console(ConsolePath + "#error=" + code));

    private static void Back(HttpContext context, AiMetrics metrics, string redirectUri, string origin, string? state, string error, string description)
    {
        metrics.OAuthAuthorization("refused");
        context.Response.Redirect(RedirectUris.Append(redirectUri, [("error", error), ("error_description", description), ("state", state), ("iss", origin)]));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Started an OAuth sign in for the client {OAuthClientId}")]
    private static partial void LogStarted(ILogger logger, OAuthClientId oAuthClientId);
}

/// <summary>The log category of the OAuth authorization.</summary>
internal sealed class AuthorizeEndpointLog;
