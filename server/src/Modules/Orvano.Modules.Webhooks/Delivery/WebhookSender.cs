using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Outbound;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>One signed request, ready to send.</summary>
/// <param name="Url">The endpoint's URL.</param>
/// <param name="MessageId">The <c>webhook-id</c>.</param>
/// <param name="Timestamp">The <c>webhook-timestamp</c>, unix seconds.</param>
/// <param name="Signature">The <c>webhook-signature</c>.</param>
/// <param name="Body">The exact bytes signed.</param>
/// <param name="Secrets">The endpoint's secret strings, kept only so the log can scrub any echo of them (spec 0058, AC-6).</param>
internal sealed record WebhookRequest(Uri Url, string MessageId, long Timestamp, string Signature, byte[] Body, IReadOnlyList<string> Secrets)
{
    /// <summary>Leaves out the signature and the secrets.</summary>
    public override string ToString() => $"WebhookRequest {{ MessageId = {MessageId}, Timestamp = {Timestamp} }}";
}

/// <summary>What the log keeps of one try's exchange (spec 0058, AC-6, AC-7).</summary>
/// <param name="RequestHeaders">The headers sent, each signature shown as <c>v1,[redacted]</c>.</param>
/// <param name="ResponseHeaders">The answer's headers as kept, or null when none came or they are withheld.</param>
/// <param name="ResponseBody">The answer's first bytes as text, or null when none came or it is withheld.</param>
/// <param name="ResponseTruncated">Whether more of the body came than was kept, or reading it stopped early.</param>
/// <param name="ResponseWithheld">Whether the answer came from an address only an operator's allowed range reaches.</param>
internal sealed record ExchangeLog(
    IReadOnlyList<HeaderEntry> RequestHeaders, IReadOnlyList<HeaderEntry>? ResponseHeaders, string? ResponseBody, bool ResponseTruncated, bool ResponseWithheld);

/// <summary>How one try ended and what the log keeps of it.</summary>
internal sealed record SendResult(DeliveryOutcome Outcome, ExchangeLog Log);

/// <summary>
/// The only sender of webhook requests (spec 0057, AC-10, AC-13 to AC-15): one <see cref="HttpClient"/> over a
/// <see cref="SocketsHttpHandler"/> whose connect step is <see cref="GuardedConnector"/>. HTTP/1.1 only, no proxy, no
/// redirect, no cookies, no compression, no pooled connection, TLS 1.2 or 1.3. Every try opens its own connection, so
/// the guard runs on every try (spec 0058, AC-3); the answer's first 4,096 bytes are read for the log, unless withheld.
/// </summary>
internal sealed class WebhookSender : IDisposable
{
    /// <summary>The <c>user-agent</c> every request sends.</summary>
    public const string UserAgent = "Orvano-Webhooks/1";

    private readonly HttpClient _client;
    private readonly TimeSpan _timeout;
    private readonly WebhookGuard _guard;

    public WebhookSender(WebhookGuard guard, IOutboundDns dns, IOptions<WebhooksOptions> options)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(options);
        _guard = guard;
        var connector = new GuardedConnector(guard.Rule, dns, guard.Own);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = connector.ConnectAsync,
            UseProxy = false,
            AllowAutoRedirect = false,
            // No traceparent or other trace header leaves for a tenant URL (AC-10): the request carries exactly its headers.
            ActivityHeadersPropagator = null,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 64,
            PooledConnectionIdleTimeout = TimeSpan.Zero,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateChainPolicy = OutboundTls.ChainPolicy(),
            },
        };
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        _timeout = options.Value.Timeout;
    }

    /// <summary>The request option that keeps a request out of traces; the same name <c>Orvano.ServiceDefaults</c> filters on (spec 0093).</summary>
    public static readonly HttpRequestOptionsKey<bool> Untraced = new("Orvano.Untraced");

    /// <summary>Sends one request and says how it ended, with its log record. Throws only when <paramref name="cancellationToken"/> fires.</summary>
    public async Task<SendResult> SendAsync(WebhookRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var timestamp = request.Timestamp.ToString(CultureInfo.InvariantCulture);
        using var message = new HttpRequestMessage(HttpMethod.Post, request.Url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(request.Body),
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        message.Headers.TryAddWithoutValidation("user-agent", UserAgent);
        message.Headers.TryAddWithoutValidation("webhook-id", request.MessageId);
        message.Headers.TryAddWithoutValidation("webhook-timestamp", timestamp);
        message.Headers.TryAddWithoutValidation("webhook-signature", request.Signature);
        message.Headers.ConnectionClose = true;
        message.Headers.ExpectContinue = false;
        // Spec 0093, AC-10: a tenant's URL never reaches a span.
        message.Options.Set(Untraced, true);
        IReadOnlyList<HeaderEntry> sent =
        [
            new("content-type", "application/json"),
            new("content-length", request.Body.Length.ToString(CultureInfo.InvariantCulture)),
            new("user-agent", UserAgent),
            new("webhook-id", request.MessageId),
            new("webhook-timestamp", timestamp),
            new("webhook-signature", LogRedaction.Signature(request.Signature)),
            new("connection", "close"),
        ];

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var clock = Stopwatch.StartNew();
        try
        {
            using var answer = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var elapsed = clock.Elapsed;
            var status = (int)answer.StatusCode;
            var outcome = status switch
            {
                >= 200 and < 300 => DeliveryOutcome.Ok(status, elapsed),
                >= 300 and < 400 => DeliveryOutcome.Fail(DeliveryOutcome.Redirect, status, elapsed),
                _ => DeliveryOutcome.Fail(DeliveryOutcome.HttpStatus, status, elapsed),
            };
            message.Options.TryGetValue(OutboundConnection.Address, out var address);
            if (_guard.Withholds(address))
            {
                return new SendResult(outcome, new ExchangeLog(sent, null, null, false, true));
            }

            var headers = LogRedaction.Headers(HeadersOf(answer), request.Secrets);
            var (body, truncated) = await ReadBodyAsync(answer, deadline.Token, cancellationToken).ConfigureAwait(false);
            return new SendResult(outcome, new ExchangeLog(sent, headers, LogRedaction.Body(body, request.Secrets), truncated, false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new SendResult(DeliveryOutcome.Fail(DeliveryOutcome.Timeout, duration: clock.Elapsed), NoAnswer(sent));
        }
        catch (HttpRequestException exception)
        {
            return new SendResult(Classify(exception, clock.Elapsed), NoAnswer(sent));
        }
    }

    private static ExchangeLog NoAnswer(IReadOnlyList<HeaderEntry> sent) => new(sent, null, null, false, false);

    // The answer's headers, then its content's, in the order they came; values as received, never parsed.
    private static IEnumerable<(string Name, string Value)> HeadersOf(HttpResponseMessage answer)
    {
        foreach (var header in answer.Headers.NonValidated)
        {
            foreach (var value in header.Value)
            {
                yield return (header.Key, value);
            }
        }

        foreach (var header in answer.Content.Headers.NonValidated)
        {
            foreach (var value in header.Value)
            {
                yield return (header.Key, value);
            }
        }
    }

    // Up to one byte past the kept size, which only proves there was more. A slow or broken body keeps what came.
    private static async Task<(byte[] Bytes, bool Truncated)> ReadBodyAsync(HttpResponseMessage answer, CancellationToken deadline, CancellationToken cancellationToken)
    {
        var buffer = new byte[LogRedaction.MaxBodyBytes + 1];
        var read = 0;
        try
        {
            await using var stream = await answer.Content.ReadAsStreamAsync(deadline).ConfigureAwait(false);
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), deadline).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (buffer[..read], true);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException)
        {
            return (buffer[..read], true);
        }

        return read > LogRedaction.MaxBodyBytes ? (buffer[..LogRedaction.MaxBodyBytes], true) : (buffer[..read], false);
    }

    /// <summary>The error code of a request that got no usable answer.</summary>
    internal static DeliveryOutcome Classify(HttpRequestException exception, TimeSpan elapsed)
    {
        if (Find<OutboundRefusedException>(exception) is { } refused)
        {
            return DeliveryOutcome.Fail(refused.Refusal == OutboundRefusal.DnsFailed ? DeliveryOutcome.DnsFailed : DeliveryOutcome.AddressNotAllowed);
        }

        if (exception.HttpRequestError == HttpRequestError.SecureConnectionError || Find<AuthenticationException>(exception) is not null)
        {
            return DeliveryOutcome.Fail(DeliveryOutcome.TlsFailed, duration: elapsed);
        }

        // The handler's 5 second connect timeout: no connection was made, so it is a connect failure, not a slow receiver.
        if (Find<TimeoutException>(exception) is not null)
        {
            return DeliveryOutcome.Fail(DeliveryOutcome.ConnectFailed, duration: elapsed);
        }

        return exception.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => DeliveryOutcome.Fail(DeliveryOutcome.DnsFailed, duration: elapsed),
            HttpRequestError.ConnectionError => DeliveryOutcome.Fail(DeliveryOutcome.ConnectFailed, duration: elapsed),
            _ => DeliveryOutcome.Fail(DeliveryOutcome.HttpStatus, duration: elapsed),
        };
    }

    public void Dispose() => _client.Dispose();

    private static T? Find<T>(Exception exception)
        where T : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is T found)
            {
                return found;
            }
        }

        return null;
    }
}
