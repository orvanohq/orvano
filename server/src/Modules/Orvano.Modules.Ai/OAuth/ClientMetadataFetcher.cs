using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Outbound;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>How a client metadata document read ended.</summary>
internal enum MetadataOutcome
{
    Found,
    Unavailable,
    Limited,
}

/// <summary>
/// Client ID metadata documents (CIMD, spec 0063 AC-4): the form check of a URL <c>client_id</c>, the cached row, and
/// the fetch on this class's own <see cref="HttpClient"/> over <see cref="GuardedConnector"/> (no proxy, no redirect, no
/// trace headers, every address checked), with the per address and concurrency limits before any fetch. A failure
/// fails closed and leaves a cached row as it was; a stale copy is never used.
/// </summary>
internal sealed partial class ClientMetadataFetcher : IDisposable
{
    public const int MaxUrlLength = 512;
    public const int MaxBodyBytes = 32 * 1024;
    public const int MaxRedirectUris = 20;

    private readonly HttpClient _client;
    private readonly SemaphoreSlim _slots;
    private readonly AddressWindowCounter _perAddress;
    private readonly NpgsqlDataSource _database;
    private readonly IOptionsMonitor<AiOptions> _options;
    private readonly AiMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger<ClientMetadataFetcher> _logger;

    public ClientMetadataFetcher(NpgsqlDataSource database, IOutboundDns dns, OwnAddresses own, IOptionsMonitor<AiOptions> options, AiMetrics metrics, TimeProvider time,
        ILogger<ClientMetadataFetcher> logger, ClientMetadataTrust? trust = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _database = database;
        _options = options;
        _metrics = metrics;
        _time = time;
        _logger = logger;
        var settings = options.CurrentValue.OAuth;
        _slots = new SemaphoreSlim(settings.MaxConcurrentFetches, settings.MaxConcurrentFetches);
        _perAddress = new AddressWindowCounter(time, TimeSpan.FromHours(1));

        // AllowLocalClientMetadata (a loopback Api:PublicUrl only, checked at startup) lifts every range but the cloud
        // metadata addresses, so a test or a developer's machine can serve a document.
        var rule = settings.AllowLocalClientMetadata
            ? new OutboundAddressRule([IPNetwork.Parse("0.0.0.0/0"), IPNetwork.Parse("::/0")])
            : OutboundAddressRule.Strict;
        var connector = new GuardedConnector(rule, dns, settings.AllowLocalClientMetadata ? null : own);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = connector.ConnectAsync,
            UseProxy = false,
            AllowAutoRedirect = false,
            ActivityHeadersPropagator = null,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateChainPolicy = OutboundTls.ChainPolicy(),
                RemoteCertificateValidationCallback = trust?.Check,
            },
        };
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Orvano-OAuth", "1"));
    }

    /// <summary>
    /// Whether <paramref name="clientId"/> has the form of a metadata document URL: <c>https://</c> in any case (or
    /// <c>http://</c> with the local switch), at most 512 characters, a path other than <c>/</c>, and no query,
    /// fragment, user info or dot segment.
    /// </summary>
    public static bool IsMetadataUrl(string? clientId, bool allowLocal)
    {
        if (clientId is null || clientId.Length > MaxUrlLength)
        {
            return false;
        }

        var https = clientId.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var http = clientId.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        if (!https && !(http && allowLocal))
        {
            return false;
        }

        if (clientId.Contains('?', StringComparison.Ordinal) || clientId.Contains('#', StringComparison.Ordinal) || clientId.Any(char.IsWhiteSpace)
            || !Uri.TryCreate(clientId, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo) || uri.Host.Length == 0)
        {
            return false;
        }

        var schemeEnd = clientId.IndexOf("://", StringComparison.Ordinal) + 3;
        var pathStart = clientId.IndexOf('/', schemeEnd);
        if (pathStart < 0)
        {
            return false;
        }

        var path = clientId[pathStart..];
        return path != "/" && !path.Split('/').Any(segment => segment is "." or ".." || segment.Equals("%2e", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase) || segment.Equals(".%2e", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("%2e.", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The request option that keeps a request out of traces; the same name <c>Orvano.ServiceDefaults</c> filters on (spec 0093).</summary>
    public static readonly HttpRequestOptionsKey<bool> Untraced = new("Orvano.Untraced");

    /// <summary>The client for a metadata document URL: the cached row within its lifetime, else a fetch under the limits.</summary>
    public async Task<(MetadataOutcome Outcome, OAuthClient? Client)> GetAsync(string url, IPAddress? caller, CancellationToken cancellationToken)
    {
        var settings = _options.CurrentValue.OAuth;
        var now = _time.GetUtcNow();
        var cached = await OAuthClients.FindAsync(_database, url, cancellationToken).ConfigureAwait(false);
        if (cached is { Kind: OAuthClientKinds.MetadataDocument, MetadataFetchedAt: { } fetchedAt } && now - fetchedAt < settings.MetadataCacheLifetime)
        {
            _metrics.OAuthMetadataFetch("cached");
            return (MetadataOutcome.Found, cached);
        }

        if (cached is { Kind: not OAuthClientKinds.MetadataDocument })
        {
            return (MetadataOutcome.Unavailable, null);
        }

        if (!_perAddress.TryCount(OAuthSecrets.LimitKey(caller), settings.MetadataFetchesPerAddressPerHour))
        {
            _metrics.OAuthMetadataFetch("failed");
            return (MetadataOutcome.Limited, null);
        }

        if (!await _slots.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _metrics.OAuthMetadataFetch("failed");
            return (MetadataOutcome.Limited, null);
        }

        (string Name, IReadOnlyList<string> RedirectUris)? document;
        try
        {
            document = await FetchAsync(url, settings.MetadataTimeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }

        if (document is not { } found)
        {
            _metrics.OAuthMetadataFetch("failed");
            return (MetadataOutcome.Unavailable, null);
        }

        var (outcome, client) = await OAuthClients.StoreMetadataAsync(_database, url, found.Name, found.RedirectUris, settings.Clients.MaxUnused,
            settings.RequestLifetime + settings.CodeLifetime, now, cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            _metrics.OAuthMetadataFetch("failed");
            return (outcome == ClientStoreOutcome.InstanceFull ? MetadataOutcome.Limited : MetadataOutcome.Unavailable, null);
        }

        _metrics.OAuthMetadataFetch("fetched");
        return (MetadataOutcome.Found, client);
    }

    public void Dispose()
    {
        _client.Dispose();
        _slots.Dispose();
    }

    internal async Task<(string Name, IReadOnlyList<string> RedirectUris)?> FetchAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var host = new Uri(url).IdnHost;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            // Spec 0093, AC-10: the URL an agent's client chose never reaches a span.
            request.Options.Set(Untraced, true);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                LogFailed(_logger, host, "status " + (int)response.StatusCode);
                return null;
            }

            if (response.Content.Headers.ContentLength > MaxBodyBytes)
            {
                LogFailed(_logger, host, "too_large");
                return null;
            }

            var body = await ReadCappedAsync(response, deadline.Token).ConfigureAwait(false);
            if (body is null)
            {
                LogFailed(_logger, host, "too_large");
                return null;
            }

            var parsed = Parse(body, url);
            if (parsed is null)
            {
                LogFailed(_logger, host, "invalid_document");
            }

            return parsed;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(_logger, host, "timeout");
            return null;
        }
        catch (HttpRequestException exception)
        {
            LogFailed(_logger, host, exception.HttpRequestError.ToString());
            return null;
        }
        catch (OutboundRefusedException)
        {
            LogFailed(_logger, host, "address_refused");
            return null;
        }
        catch (IOException)
        {
            // The answer ended inside its body.
            LogFailed(_logger, host, "cut_off");
            return null;
        }
    }

    // AC-4's document rules: client_id equals the URL exactly, a valid name, 1 to 20 valid redirect URIs, and a public
    // client asking for the code grant.
    internal static (string Name, IReadOnlyList<string> RedirectUris)? Parse(byte[] body, string url)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("client_id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != url
                || !root.TryGetProperty("client_name", out var given) || given.ValueKind != JsonValueKind.String || ClientNames.Clean(given.GetString()) is not { } name
                || !root.TryGetProperty("redirect_uris", out var uris) || uris.ValueKind != JsonValueKind.Array || uris.GetArrayLength() is 0 or > MaxRedirectUris
                || uris.EnumerateArray().Any(u => u.ValueKind != JsonValueKind.String || !RedirectUris.IsValid(u.GetString())))
            {
                return null;
            }

            if (root.TryGetProperty("token_endpoint_auth_method", out var method) && !(method.ValueKind == JsonValueKind.String && method.GetString() == "none"))
            {
                return null;
            }

            if (!HoldsWhenSent(root, "grant_types", "authorization_code") || !HoldsWhenSent(root, "response_types", "code"))
            {
                return null;
            }

            return (name, [.. uris.EnumerateArray().Select(u => u.GetString()!).Distinct(StringComparer.Ordinal)]);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Reading a string with half a surrogate pair in an escape throws InvalidOperationException.
            return null;
        }
    }

    private static bool HoldsWhenSent(JsonElement root, string member, string value) =>
        !root.TryGetProperty(member, out var list)
        || (list.ValueKind == JsonValueKind.Array && list.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == value));

    private static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the client metadata document at {Host}: {Reason}")]
    private static partial void LogFailed(ILogger logger, string host, string reason);
}

/// <summary>
/// A fixed window counter per address (spec 0063: the CIMD fetch limit per hour). Bounded: past 100,000 tracked
/// addresses it forgets ended windows, and when every window is live it refuses new addresses until one ends.
/// </summary>
internal sealed class AddressWindowCounter(TimeProvider time, TimeSpan window)
{
    private const int MaxTracked = 100_000;
    private static readonly IPAddress Unknown = IPAddress.None;
    private readonly ConcurrentDictionary<IPAddress, (DateTimeOffset Start, int Count)> _windows = new();

    /// <summary>Counts one more for <paramref name="key"/>; <see langword="false"/> when that would pass <paramref name="max"/>.</summary>
    public bool TryCount(IPAddress? key, int max)
    {
        var now = time.GetUtcNow();
        var address = key ?? Unknown;
        if (_windows.Count >= MaxTracked && !_windows.ContainsKey(address))
        {
            foreach (var (k, v) in _windows)
            {
                if (now - v.Start >= window)
                {
                    // Only the count read above: another request may have started a new one since.
                    _windows.TryRemove(new KeyValuePair<IPAddress, (DateTimeOffset Start, int Count)>(k, v));
                }
            }

            if (_windows.Count >= MaxTracked)
            {
                return false;
            }
        }

        var allowed = true;
        _windows.AddOrUpdate(address, _ => (now, 1), (_, current) =>
        {
            if (now - current.Start >= window)
            {
                return (now, 1);
            }

            if (current.Count >= max)
            {
                allowed = false;
                return current;
            }

            return (current.Start, current.Count + 1);
        });
        return allowed;
    }
}

/// <summary>
/// A certificate check for metadata document fetches in place of the system trust store. The product never registers
/// one; only a test host does, to trust its own local document server (spec 0063, AC-24).
/// </summary>
internal sealed record ClientMetadataTrust(RemoteCertificateValidationCallback Check);
