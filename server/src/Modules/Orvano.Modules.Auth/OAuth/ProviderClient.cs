using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Json;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>The rules a provider's discovery URL and document must meet (spec 0022, AC-16).</summary>
internal static class DiscoveryRules
{
    /// <summary>An absolute <c>https</c> URL, or <c>http</c> on a loopback host (a stub), with no user info.</summary>
    public static bool IsAllowedUrl(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && uri.Host.Length > 0
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && IsLoopback(uri)));

    /// <summary>
    /// Whether the URL's host is <c>localhost</c>, a name under <c>.localhost</c> (loopback by RFC 6761, and a secure
    /// context in browsers) or a loopback address.
    /// </summary>
    public static bool IsLoopback(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
    }

    /// <summary>
    /// Why the document cannot be used, or <see langword="null"/>: its issuer must have the discovery URL's origin, and
    /// its token and JWKS endpoints must be <c>https</c> (or <c>http</c> on a loopback host when the discovery URL is),
    /// so the setting that points at a stub can never become a downgrade.
    /// </summary>
    public static string? Problem(Uri discovery, OpenIdConnectConfiguration document)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(document);
        if (!Uri.TryCreate(document.Issuer, UriKind.Absolute, out var issuer) || !SameOrigin(issuer, discovery))
        {
            return "issuer_origin";
        }

        if (!Uri.TryCreate(document.AuthorizationEndpoint, UriKind.Absolute, out var authorize) || !Secure(authorize, discovery))
        {
            return "authorization_endpoint";
        }

        if (!Uri.TryCreate(document.TokenEndpoint, UriKind.Absolute, out var token) || !Secure(token, discovery))
        {
            return "token_endpoint";
        }

        return !Uri.TryCreate(document.JwksUri, UriKind.Absolute, out var jwks) || !Secure(jwks, discovery) ? "jwks_uri" : null;
    }

    private static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    private static bool Secure(Uri endpoint, Uri discovery) =>
        endpoint.UserInfo.Length == 0 && (endpoint.Scheme == Uri.UriSchemeHttps
            || (endpoint.Scheme == Uri.UriSchemeHttp && discovery.Scheme == Uri.UriSchemeHttp && IsLoopback(endpoint) && IsLoopback(discovery)));
}

/// <summary>Why a provider step failed: the redirect's error code, and a reason for the log (never a token or claim).</summary>
internal sealed record ProviderFailure(bool Unavailable, string Reason);

/// <summary>What a token exchange gave: the checked claims, or the failure.</summary>
internal sealed record ProviderExchange(ProviderClaims? Claims, ProviderFailure? Failure);

/// <summary>What one code exchange needs.</summary>
/// <param name="Provider">The provider row, its secret still sealed.</param>
/// <param name="Secret">Google's client secret or Apple's private key PEM, opened for this exchange only.</param>
/// <param name="Code">The provider's authorization code.</param>
/// <param name="CallbackUrl">The flow's callback URL, sent again as <c>redirect_uri</c>.</param>
/// <param name="Verifier">Orvano's PKCE verifier, for Google; <see langword="null"/> for Apple.</param>
/// <param name="Nonce">The nonce the ID token must carry.</param>
/// <param name="AppleUser">Apple's <c>user</c> form field from the first authorization, or <see langword="null"/>.</param>
internal sealed record ProviderExchangeRequest(OAuthProvider Provider, SecretValue Secret, string Code, string CallbackUrl, string? Verifier, string Nonce, string? AppleUser);

/// <summary>
/// Orvano's client of Google and Apple (spec 0022, "Provider endpoints"): each provider's discovery document and signing
/// keys through one <see cref="ConfigurationManager{T}"/> per discovery URL (the last good copy kept when a refresh
/// fails), the code exchange through the named <see cref="HttpClient"/> <c>oauth</c>, and the ID token checks of AC-5.
/// </summary>
internal sealed partial class ProviderClient(IHttpClientFactory httpClients, IOptions<AuthOptions> options, TimeProvider time)
{
    /// <summary>The named <see cref="HttpClient"/>: no redirects followed, no trace headers, no loggers.</summary>
    public const string ClientName = "oauth";

    private static readonly string[] NameParts = ["firstName", "lastName"];

    /// <summary>The largest token answer read; a larger one is unusable.</summary>
    public const int MaxAnswerBytes = 1024 * 1024;

    private const string GoogleBareIssuer = "accounts.google.com";

    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    /// <summary>The least time between two reads for an unknown key, so made up key IDs cannot make Orvano flood a provider.</summary>
    private static readonly TimeSpan KeyReadInterval = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, DiscoverySource> _sources = new(StringComparer.Ordinal);

    /// <summary>The provider's discovery document, checked as AC-16, or the failure (unavailable).</summary>
    public async Task<(OpenIdConnectConfiguration? Document, ProviderFailure? Failure)> DiscoverAsync(string provider, CancellationToken cancellationToken)
    {
        var url = options.Value.OAuth.For(provider).DiscoveryUrl;
        OpenIdConnectConfiguration document;
        try
        {
            document = await SourceOf(url).ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsUnreachable(exception) && !cancellationToken.IsCancellationRequested)
        {
            return (null, new ProviderFailure(true, "discovery_unreachable"));
        }

        var problem = DiscoveryRules.Problem(new Uri(url), document);
        return problem is null ? (document, null) : (null, new ProviderFailure(true, "discovery_" + problem));
    }

    /// <summary>
    /// <see cref="DiscoverAsync"/> for a token that names a key the cached set lacks: the provider may have
    /// rotated, so its keys are read again first, and the last good ones stay when they cannot be.
    /// </summary>
    private async Task<(OpenIdConnectConfiguration? Document, ProviderFailure? Failure)> DiscoverAgainAsync(string provider, CancellationToken cancellationToken)
    {
        await SourceOf(options.Value.OAuth.For(provider).DiscoveryUrl).ReadAgainAsync(cancellationToken).ConfigureAwait(false);
        return await DiscoverAsync(provider, cancellationToken).ConfigureAwait(false);
    }

    private DiscoverySource SourceOf(string url) => _sources.GetOrAdd(url, u => new DiscoverySource(() => Create(u)));

    private static bool IsUnreachable(Exception exception) =>
        exception is InvalidOperationException or HttpRequestException or IOException or OperationCanceledException;

    /// <summary>
    /// Exchanges the provider's code at its token endpoint and checks the ID token in the answer. Every failure is a
    /// reason for the log, never the answer's body; provider tokens are dropped once the ID token is read.
    /// </summary>
    public async Task<ProviderExchange> ExchangeAsync(ProviderExchangeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var provider = request.Provider;
        var (document, failure) = await DiscoverAsync(provider.Provider, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return new ProviderExchange(null, failure);
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", request.Code),
            new("redirect_uri", request.CallbackUrl),
            new("client_id", provider.ClientId),
        };
        if (provider.Provider == OAuthProviderNames.Apple)
        {
            string? secret;
            try
            {
                secret = AppleClientSecret.Create(request.Secret.Reveal(), provider.AppleTeamId!, provider.AppleKeyId!, provider.ClientId, document.Issuer, time.GetUtcNow());
            }
            catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or ArgumentException)
            {
                return Failed("apple_key_unreadable");
            }

            form.Add(new("client_secret", secret));
        }
        else
        {
            form.Add(new("client_secret", request.Secret.Reveal()));
            form.Add(new("code_verifier", request.Verifier!));
        }

        // HttpClient.Timeout ends with the answer's headers, so a deadline of its own covers the body too.
        string? idToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.Value.OAuth.Timeout);
        try
        {
            using var client = httpClients.CreateClient(ClientName);
            using var content = new FormUrlEncodedContent(form);
            using var message = new HttpRequestMessage(HttpMethod.Post, document.TokenEndpoint) { Content = content };
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var body = await ReadLimitedAsync(response.Content, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                // A provider that is overloaded or down did not judge the sign in: trying again may work.
                var unavailable = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                return new ProviderExchange(null, new ProviderFailure(unavailable, $"token_endpoint_{(int)response.StatusCode}{ErrorValue(body)}"));
            }

            idToken = ReadIdToken(body);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            return new ProviderExchange(null, new ProviderFailure(true, "token_endpoint_unreachable"));
        }

        if (idToken is null)
        {
            return Failed("id_token_missing");
        }

        return await CheckIdTokenAsync(provider, document, idToken, request.Nonce, request.AppleUser, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProviderExchange> CheckIdTokenAsync(OAuthProvider provider, OpenIdConnectConfiguration document, string idToken, string nonce,
        string? appleUser, CancellationToken cancellationToken)
    {
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        var issuers = IssuersOf(provider.Provider, document.Issuer);
        var parameters = new TokenValidationParameters
        {
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ValidIssuers = issuers,
            ValidAudience = provider.ClientId,
            IssuerSigningKeys = document.SigningKeys,
            ValidateLifetime = false,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            TryAllIssuerSigningKeys = false,
        };

        var result = await handler.ValidateTokenAsync(idToken, parameters).ConfigureAwait(false);
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            // A key the cached JWKS does not have: the provider may have rotated, so read the keys again once.
            var refreshed = await DiscoverAgainAsync(provider.Provider, cancellationToken).ConfigureAwait(false);
            if (refreshed.Document is null)
            {
                return new ProviderExchange(null, refreshed.Failure);
            }

            parameters.IssuerSigningKeys = refreshed.Document.SigningKeys;
            result = await handler.ValidateTokenAsync(idToken, parameters).ConfigureAwait(false);
        }

        if (!result.IsValid || result.SecurityToken is not JsonWebToken token)
        {
            return Failed("id_token_" + ReasonOf(result.Exception));
        }

        // exp and iat against Orvano's clock, with a minute of skew.
        var now = time.GetUtcNow();
        if (token.ValidTo == DateTime.MinValue || new DateTimeOffset(token.ValidTo, TimeSpan.Zero) + ClockSkew <= now)
        {
            return Failed("id_token_expired");
        }

        if (!token.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Iat, out var iat) || DateTimeOffset.FromUnixTimeSeconds(iat) - ClockSkew > now)
        {
            return Failed("id_token_iat");
        }

        var subject = token.Subject;
        if (string.IsNullOrEmpty(subject) || subject.Length > 255)
        {
            return Failed("id_token_sub");
        }

        var hasNonce = token.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Nonce, out var tokenNonce);
        if ((provider.Provider == OAuthProviderNames.Google || hasNonce) && !string.Equals(tokenNonce, nonce, StringComparison.Ordinal))
        {
            return Failed("id_token_nonce");
        }

        var email = token.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Email, out var emailValue) && !string.IsNullOrWhiteSpace(emailValue) ? emailValue : null;
        var name = provider.Provider == OAuthProviderNames.Apple
            ? AppleName(appleUser)
            : token.TryGetPayloadValue<string>("name", out var nameValue) ? CleanName(nameValue) : null;
        return new ProviderExchange(new ProviderClaims(subject, email, EmailVerified(token), name), null);
    }

    // The discovery issuer, and for Google also the bare accounts.google.com its tokens may carry (spec 0022).
    private static string[] IssuersOf(string provider, string issuer) =>
        provider == OAuthProviderNames.Google && issuer == "https://" + GoogleBareIssuer ? [issuer, GoogleBareIssuer] : [issuer];

    // email_verified as a JSON boolean or the strings "true" and "false"; anything else, or none, is false.
    internal static bool EmailVerified(JsonWebToken token)
    {
        if (token.TryGetPayloadValue<bool>("email_verified", out var verified))
        {
            return verified;
        }

        return token.TryGetPayloadValue<string>("email_verified", out var text) && text == "true";
    }

    /// <summary>
    /// Apple's name, from the <c>user</c> form field of the first authorization: JSON of at most 4 KB, only
    /// <c>name.firstName</c> and <c>name.lastName</c> joined by a space, cleaned as <see cref="CleanName"/>.
    /// </summary>
    internal static string? AppleName(string? user)
    {
        if (string.IsNullOrEmpty(user) || user.Length > 4096)
        {
            return null;
        }

        try
        {
            using var json = JsonText.Parse(user);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var parts = NameParts
                .Select(part => name.TryGetProperty(part, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)
                .Where(part => !string.IsNullOrWhiteSpace(part));
            return CleanName(string.Join(' ', parts));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A display name with control characters removed, trimmed, cut to 200 characters; empty becomes <see langword="null"/>.</summary>
    internal static string? CleanName(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var cleaned = new string([.. text.Where(c => !char.IsControl(c))]).Trim();
        if (cleaned.Length > 200)
        {
            cleaned = cleaned[..200].TrimEnd();
        }

        return cleaned.Length == 0 ? null : cleaned;
    }

    private ConfigurationManager<OpenIdConnectConfiguration> Create(string url)
    {
        var client = httpClients.CreateClient(ClientName);
        client.Timeout = options.Value.OAuth.Timeout;
        var retriever = new HttpDocumentRetriever(client) { RequireHttps = !DiscoveryRules.IsLoopback(new Uri(url)) };
        return new ConfigurationManager<OpenIdConnectConfiguration>(url, new OpenIdConnectConfigurationRetriever(), retriever);
    }

    /// <summary>
    /// One discovery URL's document and keys. The library's own refresh runs in the background, so a caller that needs
    /// the new keys now would still get the old ones: <see cref="ReadAgainAsync"/> reads them into a new manager, which
    /// waits for its first read, and only a good read replaces the old one.
    /// </summary>
    private sealed class DiscoverySource(Func<ConfigurationManager<OpenIdConnectConfiguration>> create)
    {
        private readonly Lock _lock = new();
        private volatile ConfigurationManager<OpenIdConnectConfiguration> _manager = create();
        private Task? _again;
        private long _againAt;

        public Task<OpenIdConnectConfiguration> ReadAsync(CancellationToken cancellationToken) => _manager.GetConfigurationAsync(cancellationToken);

        /// <summary>Reads the keys again and waits for them; callers at the same time, or right after, share one read.</summary>
        public Task ReadAgainAsync(CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                if (_again is null || (_again.IsCompleted && Stopwatch.GetElapsedTime(Volatile.Read(ref _againAt)) >= KeyReadInterval))
                {
                    _again = ReplaceAsync();
                }

                return _again.WaitAsync(cancellationToken);
            }
        }

        private async Task ReplaceAsync()
        {
            try
            {
                var next = create();
                await next.GetConfigurationAsync(CancellationToken.None).ConfigureAwait(false);
                _manager = next;
            }
            catch (Exception exception) when (IsUnreachable(exception))
            {
                // The last good keys stay.
            }
            finally
            {
                Volatile.Write(ref _againAt, Stopwatch.GetTimestamp());
            }
        }
    }

    private static async Task<string> ReadLimitedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaxAnswerBytes)
        {
            return "";
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxAnswerBytes)
            {
                return "";
            }

            buffer.Write(chunk, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    internal static string? ReadIdToken(string body)
    {
        try
        {
            using var json = JsonText.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("id_token", out var token) && token.ValueKind == JsonValueKind.String
                ? token.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The token endpoint's own error value (such as invalid_grant), safe to log: a short word, never a token.
    internal static string ErrorValue(string body)
    {
        try
        {
            using var json = JsonText.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                && error.GetString() is { Length: > 0 and <= 64 } value && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return "_" + value;
            }
        }
        catch (JsonException)
        {
        }

        return "";
    }

    private static string ReasonOf(Exception? exception) => exception switch
    {
        SecurityTokenInvalidAlgorithmException => "algorithm",
        SecurityTokenInvalidIssuerException => "issuer",
        SecurityTokenInvalidAudienceException => "audience",
        SecurityTokenSignatureKeyNotFoundException => "key_not_found",
        SecurityTokenInvalidSignatureException => "signature",
        SecurityTokenNoExpirationException => "no_expiration",
        SecurityTokenMalformedException => "malformed",
        _ => "invalid",
    };

    private static ProviderExchange Failed(string reason) => new(null, new ProviderFailure(false, reason));

    /// <summary>Reads a time for <c>Retry-After</c>: the 30 seconds of AC-4.</summary>
    public static string RetryAfter => 30.ToString(CultureInfo.InvariantCulture);
}
