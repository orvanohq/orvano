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
internal sealed record WebhookRequest(Uri Url, string MessageId, long Timestamp, string Signature, byte[] Body);

/// <summary>
/// The only sender of webhook requests (spec 0057, AC-10, AC-13 to AC-15): one <see cref="HttpClient"/> over a
/// <see cref="SocketsHttpHandler"/> whose connect step is <see cref="GuardedConnector"/>. HTTP/1.1 only, no proxy, no
/// redirect, no cookies, no compression, no pooled connection, TLS 1.2 or 1.3; the answer's body is never read.
/// </summary>
internal sealed class WebhookSender : IDisposable
{
    /// <summary>The <c>user-agent</c> every request sends.</summary>
    public const string UserAgent = "Orvano-Webhooks/1";

    private readonly HttpClient _client;
    private readonly TimeSpan _timeout;

    public WebhookSender(WebhookGuard guard, IOutboundDns dns, IOptions<WebhooksOptions> options)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(options);
        var connector = new GuardedConnector(guard.Rule, dns);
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
            SslOptions = new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
        };
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        _timeout = options.Value.Timeout;
    }

    /// <summary>Sends one request and says how it ended. Throws only when <paramref name="cancellationToken"/> fires.</summary>
    public async Task<DeliveryOutcome> SendAsync(WebhookRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var message = new HttpRequestMessage(HttpMethod.Post, request.Url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(request.Body),
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        message.Headers.TryAddWithoutValidation("user-agent", UserAgent);
        message.Headers.TryAddWithoutValidation("webhook-id", request.MessageId);
        message.Headers.TryAddWithoutValidation("webhook-timestamp", request.Timestamp.ToString(CultureInfo.InvariantCulture));
        message.Headers.TryAddWithoutValidation("webhook-signature", request.Signature);
        message.Headers.ConnectionClose = true;
        message.Headers.ExpectContinue = false;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var clock = Stopwatch.StartNew();
        try
        {
            using var answer = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var status = (int)answer.StatusCode;
            return status switch
            {
                >= 200 and < 300 => DeliveryOutcome.Ok(status, clock.Elapsed),
                >= 300 and < 400 => DeliveryOutcome.Fail(DeliveryOutcome.Redirect, status, clock.Elapsed),
                _ => DeliveryOutcome.Fail(DeliveryOutcome.HttpStatus, status, clock.Elapsed),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return DeliveryOutcome.Fail(DeliveryOutcome.Timeout, duration: clock.Elapsed);
        }
        catch (HttpRequestException exception)
        {
            return Classify(exception, clock.Elapsed);
        }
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
