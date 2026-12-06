using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orvano.Modules.Auth.Passwords;

/// <summary>What a breach check found (the <c>result</c> tag of <c>orvano.auth.breach_checks</c>).</summary>
internal enum BreachResult
{
    /// <summary>The range answer does not list the password.</summary>
    Clean,

    /// <summary>The range answer lists the password with a count above 0: refuse it.</summary>
    Breached,

    /// <summary>The range API could not answer, or the breaker is open: accept the password (fail open).</summary>
    Unavailable,

    /// <summary><c>Auth:BreachedPasswords:Enabled</c> is off: nothing was sent.</summary>
    Off,
}

/// <summary>Checks a password against known data breaches. A seam for tests; production uses <see cref="BreachedPasswordCheck"/>.</summary>
internal interface IBreachedPasswordCheck
{
    /// <summary>Checks the password, already NFKC normalized. Never throws for a network failure: that is <see cref="BreachResult.Unavailable"/>.</summary>
    Task<BreachResult> CheckAsync(string normalizedPassword, CancellationToken cancellationToken);
}

/// <summary>
/// The Pwned Passwords range query (spec 0018, "Breach check"): only the first 5 hex characters of the password's SHA-1
/// leave the process, with <c>Add-Padding</c> so answer sizes say nothing. Fails open on any trouble, with a warning at
/// most once a minute; after 5 unavailable checks in a row it skips the call for 60 seconds. The request carries no
/// trace mark (<see cref="Untraced"/>) and the client has no loggers, so no log line or span holds the prefix.
/// </summary>
internal sealed partial class BreachedPasswordCheck(
    IHttpClientFactory clients,
    IOptions<AuthOptions> options,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<BreachedPasswordCheck> logger) : IBreachedPasswordCheck
{
    /// <summary>The named <see cref="HttpClient"/> the check sends through.</summary>
    public const string ClientName = "breached_passwords";

    /// <summary>The largest range answer read; a longer one counts as unreadable.</summary>
    public const int MaxAnswerBytes = 1024 * 1024;

    /// <summary>Unavailable checks in a row that open the breaker.</summary>
    public const int BreakerThreshold = 5;

    /// <summary>How long the breaker stays open, and the least time between two warnings.</summary>
    public static readonly TimeSpan BreakerOpen = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The request option the ServiceDefaults HTTP client trace filter drops (its name must match
    /// <c>Microsoft.Extensions.Hosting.Extensions.UntracedRequest</c> in ServiceDefaults), so no span records the range request's path.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> Untraced = new("Orvano.Untraced");

    private readonly Lock _gate = new();
    private int _unavailableInRow;
    private DateTimeOffset _openUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _lastWarning = DateTimeOffset.MinValue;

    public async Task<BreachResult> CheckAsync(string normalizedPassword, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(normalizedPassword);
        var settings = options.Value.BreachedPasswords;
        if (!settings.Enabled)
        {
            metrics.BreachCheck("off");
            return BreachResult.Off;
        }

        lock (_gate)
        {
            if (time.GetUtcNow() < _openUntil)
            {
                metrics.BreachCheck("unavailable");
                return BreachResult.Unavailable;
            }
        }

#pragma warning disable CA5350 // The range API is keyed by SHA-1; the hash is a lookup key here, never stored or trusted.
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(normalizedPassword)));
#pragma warning restore CA5350
        var rangeUrl = new Uri(settings.RangeUrl);
        string? failure;
        var breached = false;
        try
        {
            (breached, failure) = await QueryAsync(rangeUrl, hash, settings.Timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            failure = "the request timed out";
        }
        catch (HttpRequestException exception)
        {
            failure = exception.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "the host name did not resolve",
                HttpRequestError.ConnectionError => "the connection failed",
                HttpRequestError.SecureConnectionError => "the TLS handshake failed",
                HttpRequestError.ProxyTunnelError => "the proxy refused the tunnel",
                _ => "the request failed",
            };
        }
        catch (IOException)
        {
            failure = "the connection broke";
        }

        if (failure is not null)
        {
            Unavailable(rangeUrl.Host, failure);
            return BreachResult.Unavailable;
        }

        lock (_gate)
        {
            _unavailableInRow = 0;
        }

        metrics.BreachCheck(breached ? "breached" : "clean");
        return breached ? BreachResult.Breached : BreachResult.Clean;
    }

    // Answers whether the suffix is listed, or why the answer could not be used.
    private async Task<(bool Breached, string? Failure)> QueryAsync(Uri rangeUrl, string hash, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(rangeUrl, hash[..5]));
        request.Headers.TryAddWithoutValidation("Add-Padding", "true");
        request.Headers.TryAddWithoutValidation("User-Agent", "Orvano");
        request.Options.Set(Untraced, true);

        var client = clients.CreateClient(ClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (false, $"it answered {(int)response.StatusCode}");
        }

        if (response.Content.Headers.ContentLength > MaxAnswerBytes)
        {
            return (false, "the answer was too large");
        }

        var buffer = new byte[MaxAnswerBytes + 1];
        var read = 0;
        var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            int last;
            while (read < buffer.Length && (last = await stream.ReadAsync(buffer.AsMemory(read), deadline.Token).ConfigureAwait(false)) > 0)
            {
                read += last;
            }
        }

        if (read > MaxAnswerBytes)
        {
            return (false, "the answer was too large");
        }

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(buffer, 0, read);
        }
        catch (DecoderFallbackException)
        {
            return (false, "the answer was not readable");
        }

        var suffix = hash.AsSpan(5);
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon != 35 || !int.TryParse(line[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {
                return (false, "the answer was not readable");
            }

            // Padding rows carry a count of 0 and never match a real password.
            if (count > 0 && line[..colon].Equals(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return (true, null);
            }
        }

        return (false, null);
    }

    private void Unavailable(string host, string reason)
    {
        metrics.BreachCheck("unavailable");
        var now = time.GetUtcNow();
        var warn = false;
        lock (_gate)
        {
            if (++_unavailableInRow >= BreakerThreshold)
            {
                _openUntil = now + BreakerOpen;
            }

            if (now - _lastWarning >= BreakerOpen)
            {
                _lastWarning = now;
                warn = true;
            }
        }

        if (warn)
        {
            LogUnavailable(logger, host, reason);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The breached password check could not use {Host}: {Reason}. New passwords are accepted unchecked until it answers again.")]
    private static partial void LogUnavailable(ILogger logger, string host, string reason);
}
