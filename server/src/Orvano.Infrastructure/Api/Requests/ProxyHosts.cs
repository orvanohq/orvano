using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Outbound;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>
/// The addresses of the reverse proxies named in <c>Api:ProxyHosts</c> (spec 0101, AC-14). They are looked up again every
/// 30 seconds and when an unknown peer calls (at most once a second), so a restarted proxy is known at its first request.
/// A failed lookup keeps the last answer.
/// </summary>
internal sealed partial class ProxyHosts(IOptions<ApiOptions> options, IOutboundDns dns, TimeProvider time, ILogger<ProxyHosts> logger)
{
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MissRefreshAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private readonly IReadOnlyList<string> _hosts = options.Value.ProxyHostList;
    private readonly Dictionary<string, IPAddress[]> _byHost = new(StringComparer.OrdinalIgnoreCase);
    private volatile HashSet<IPAddress> _known = [];
    private DateTimeOffset _refreshedAt = DateTimeOffset.MinValue;
    private Task _refresh = Task.CompletedTask;

    /// <summary>Whether any proxy is named.</summary>
    public bool Enabled => _hosts.Count > 0;

    /// <summary>Whether <paramref name="peer"/> is one of the proxies.</summary>
    public async ValueTask<bool> ContainsAsync(IPAddress? peer)
    {
        if (RequestContextMiddleware.Normalize(peer) is not { } address)
        {
            return false;
        }

        if (_known.Contains(address))
        {
            _ = RefreshAfterAsync(RefreshAfter);
            return true;
        }

        await RefreshAfterAsync(MissRefreshAfter).ConfigureAwait(false);
        return _known.Contains(address);
    }

    // The running refresh, or a new one when the last started at least minimum ago. It never throws.
    private Task RefreshAfterAsync(TimeSpan minimum)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (_refresh.IsCompleted && now - _refreshedAt >= minimum)
            {
                _refreshedAt = now;
                _refresh = RefreshAsync();
            }

            return _refresh;
        }
    }

    private async Task RefreshAsync()
    {
        foreach (var host in _hosts)
        {
            try
            {
                using var timeout = new CancellationTokenSource(LookupTimeout);
                _byHost[host] = IPAddress.TryParse(host, out var literal)
                    ? [literal]
                    : await dns.ResolveAsync(host, timeout.Token).WaitAsync(LookupTimeout).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SocketException or OperationCanceledException or TimeoutException or ArgumentException)
            {
                LogLookupFailed(logger, host, exception);
            }
        }

        _known = [.. _byHost.Values.SelectMany(a => a).Select(a => RequestContextMiddleware.Normalize(a)!)];
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The reverse proxy {Host} of Api:ProxyHosts could not be looked up; its last addresses stay in use")]
    private static partial void LogLookupFailed(ILogger logger, string host, Exception exception);
}

/// <summary>Drops the forwarding headers of a peer that is not a named reverse proxy, before stage 1 reads them (spec 0101, AC-14).</summary>
internal sealed class ProxyHostsMiddleware(RequestDelegate next, ProxyHosts proxies)
{
    private static readonly string[] Headers = ["X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host"];

    public async Task InvokeAsync(HttpContext context)
    {
        var headers = context.Request.Headers;
        if (proxies.Enabled && Headers.Any(headers.ContainsKey) && !await proxies.ContainsAsync(context.Connection.RemoteIpAddress).ConfigureAwait(false))
        {
            foreach (var name in Headers)
            {
                headers.Remove(name);
            }
        }

        await next(context).ConfigureAwait(false);
    }
}
