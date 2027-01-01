using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Egress;

/// <summary>
/// The only way out of a sandbox (spec 0053, AC-7): a small forwarding proxy on <c>Egress:Port</c>. It serves only
/// connections that arrive on a project network from a container the executor registered there, checks the host
/// against the allowlist of the container's kind and the port against the port list, resolves the name once, refuses
/// when any address is denied, and connects to one of exactly the checked addresses.
/// </summary>
internal sealed class EgressProxy(
    AddressMap addresses,
    IOptions<ExecutorSettings> options,
    ExecutorMetrics metrics,
    ILogger<EgressProxy> logger) : BackgroundService
{
    private static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FirstAcceptWait = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxAcceptWait = TimeSpan.FromSeconds(5);

    private readonly byte[] _sourceKey = SandboxSource.DeriveKey(options.Value.Token!);
    private readonly SemaphoreSlim _resolves = new(32, 32);
    private readonly ConcurrentDictionary<string, int> _perProject = new();
    private int _total;
    private DeniedRanges? _denied;
    private (IReadOnlyList<IPNetwork> Networks, DateTimeOffset At) _ownSubnets = ([], DateTimeOffset.MinValue);

    /// <summary>How long a client may go on sending what was answered or refused before its end, so that it reads the answer.</summary>
    internal TimeSpan LingerLimit { get; set; } = TimeSpan.FromSeconds(10);

    private EgressSettings Settings => options.Value.Egress;

    private DeniedRanges Denied => _denied ??= new DeniedRanges(
        [.. Settings.AllowPrivateList.Select(IPNetwork.Parse)],
        AlwaysDenied);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Any, Settings.Port));
        listener.Listen(512);
        logger.EgressListening(Settings.Port);
        var wait = FirstAcceptWait;
        while (!stoppingToken.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(stoppingToken);
                wait = FirstAcceptWait;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException e)
            {
                // One failed accept (a peer that left, no file handle free) never ends the proxy.
                logger.EgressAcceptFailed(e.SocketErrorCode.ToString(), wait.TotalMilliseconds);
                await Task.Delay(wait, stoppingToken);
                wait = wait * 2 > MaxAcceptWait ? MaxAcceptWait : wait * 2;
                continue;
            }

            _ = Task.Run(() => ServeAsync(client, stoppingToken), CancellationToken.None);
        }
    }

    private async Task ServeAsync(Socket client, CancellationToken stopping)
    {
        using var _ = client;
        var local = SubnetPool.Normalize(((IPEndPoint)client.LocalEndPoint!).Address);
        var remote = SubnetPool.Normalize(((IPEndPoint)client.RemoteEndPoint!).Address);
        var pool = SubnetPool.Parse(options.Value.Sandbox.SubnetPool);
        if (!pool.Contains(local))
        {
            // Port 3128 serves the sandbox networks only.
            return;
        }

        await using var stream = new NetworkStream(client, ownsSocket: false);
        var source = addresses.Source(local, remote);
        if (source is null)
        {
            await RefuseAsync(stream, 403, null, "the connection does not come from a sandbox container on this network");
            TakeArrived(client);
            logger.EgressUnregistered(remote.ToString(), local.ToString());
            metrics.EgressDenied("not_registered");
            return;
        }

        var projectCount = _perProject.AddOrUpdate(source.ProjectId, 1, (_, n) => n + 1);
        var all = Interlocked.Increment(ref _total);
        try
        {
            if (projectCount > Settings.MaxTunnelsPerProject || all > Settings.MaxTunnels)
            {
                // Past its share, so it is not held while its client sends: that would be a way around the limit.
                await RefuseAsync(stream, 503, null, "too many egress connections");
                TakeArrived(client);
                metrics.EgressDenied("busy");
                return;
            }

            await HandleAsync(stream, client, source, stopping);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // A side went away.
        }
        finally
        {
            _perProject.AddOrUpdate(source.ProjectId, 0, (_, n) => n - 1);
            Interlocked.Decrement(ref _total);
        }
    }

    private async Task HandleAsync(NetworkStream stream, Socket client, AddressLease source, CancellationToken stopping)
    {
        using var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        headTimeout.CancelAfter(HeadTimeout);
        var (head, extra) = await ReadHeadAsync(stream, headTimeout.Token);
        if (head is null)
        {
            await RefuseAsync(stream, 400, null, "bad request");
            await DrainAsync(Unread.ToTheEnd(stream, client, headTimeout), stopping);
            return;
        }

        var parsed = EgressRequest.Parse(head);
        if (parsed.Request is not { } request)
        {
            await DenyAsync(stream, source, parsed.Refusal, "?", 0, Unread.ToTheEnd(stream, client, headTimeout), stopping);
            return;
        }

        var unread = Unread.Of(request, extra, stream, client);

        if (request.Host == Settings.ApiHost)
        {
            await ServeApiAsync(stream, client, source, request, extra, stopping);
            return;
        }

        if (!Settings.PortList.Contains(request.Port))
        {
            await DenyAsync(stream, source, EgressRefusal.PortNotAllowed, request.Host, request.Port, unread, stopping);
            return;
        }

        var hosts = source.Kind == SandboxKind.Build ? Settings.BuildHostList : Settings.RunHostList;
        if (!HostPattern.Matches(hosts, request.Host))
        {
            await DenyAsync(stream, source, EgressRefusal.HostNotAllowed, request.Host, request.Port, unread, stopping);
            return;
        }

        var targets = await ResolveAsync(request.Host, stopping);
        if (targets.Count == 0 || targets.Any(Denied.IsDenied))
        {
            await DenyAsync(stream, source, EgressRefusal.AddressNotAllowed, request.Host, request.Port, unread, stopping);
            return;
        }

        using var upstream = await ConnectAsync(targets, request.Port, stopping);
        if (upstream is null)
        {
            await RefuseAsync(stream, 502, null, "the destination did not answer");
            await DrainAsync(unread, stopping);
            return;
        }

        metrics.EgressAllowed();
        logger.EgressAllowed(source.ProjectId, request.Host, request.Port);
        await using var up = new NetworkStream(upstream, ownsSocket: false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        lifetime.CancelAfter(Settings.MaxTunnelLifetime);
        var idle = new IdleWatch(Settings.IdleTimeout, lifetime);

        if (request.IsConnect)
        {
            await stream.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), lifetime.Token);
            if (extra.Length > 0)
            {
                await up.WriteAsync(extra, lifetime.Token);
            }

            await Task.WhenAll(
                CopyAsync(stream, up, upstream, idle, lifetime.Token),
                CopyAsync(up, stream, client, idle, lifetime.Token));
            return;
        }

        await ForwardPlainAsync(stream, stream, client, up, request.UpstreamHead(), request.ContentLength, extra, idle, lifetime.Token);
    }

    /// <summary>
    /// The API route (spec 0062, AC-16): a run container's request to <c>Egress:ApiHost</c> goes to
    /// <c>Egress:ApiUpstream</c>, only under <c>/v1/</c>, with the forwarding headers removed. It comes either plain or as
    /// one plain request inside a <c>CONNECT</c> to port 80 (how Node's <c>fetch</c> sends plain http through a proxy). A
    /// build container, a port other than 80 and a route turned off are refused.
    /// </summary>
    private async Task ServeApiAsync(NetworkStream stream, Socket client, AddressLease source, EgressRequest request, byte[] extra, CancellationToken stopping)
    {
        var upstreamUri = Settings.ApiUpstreamUri;
        var unread = Unread.Of(request, extra, stream, client);
        if (source.Kind == SandboxKind.Build || upstreamUri is null)
        {
            await DenyAsync(stream, source, EgressRefusal.HostNotAllowed, request.Host, request.Port, unread, stopping);
            return;
        }

        if (request.Port != 80)
        {
            await DenyAsync(stream, source, EgressRefusal.PortNotAllowed, request.Host, request.Port, unread, stopping);
            return;
        }

        if (!request.IsConnect)
        {
            await ForwardApiAsync(stream, stream, client, source, request, extra, upstreamUri, stopping);
            return;
        }

        // The tunnel carries exactly one plain HTTP/1.1 request, checked like a plain one; never TLS, never a second.
        await stream.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), stopping);
        var tunnel = new PrefixedStream(extra, stream);
        using var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        headTimeout.CancelAfter(HeadTimeout);
        int first;
        try
        {
            first = await tunnel.ReadByteAsync(headTimeout.Token);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            first = -1;
        }

        if (first < 0)
        {
            return;
        }

        if (first == ApiRoute.TlsHandshake)
        {
            metrics.EgressDenied("tls_in_tunnel");
            logger.EgressDenied(source.ProjectId, request.Host, request.Port, "tls_in_tunnel");
            return;
        }

        tunnel.Unread((byte)first);
        var (head, more) = await ReadHeadAsync(tunnel, headTimeout.Token);
        if (head is null || ApiRoute.AbsoluteForm(head) is not { } absolute)
        {
            await DenyAsync(stream, source, EgressRefusal.BadRequest, request.Host, request.Port, Unread.ToTheEnd(tunnel, client, headTimeout), stopping);
            return;
        }

        var parsed = EgressRequest.Parse(absolute);
        if (parsed.Request is not { } inner)
        {
            await DenyAsync(stream, source, parsed.Refusal, request.Host, request.Port, Unread.ToTheEnd(tunnel, client, headTimeout), stopping);
            return;
        }

        unread = Unread.Of(inner, more, tunnel, client);

        if (inner.IsConnect)
        {
            await DenyAsync(stream, source, EgressRefusal.BadRequest, inner.Host, inner.Port, unread, stopping);
            return;
        }

        if (inner.Host != Settings.ApiHost)
        {
            await DenyAsync(stream, source, EgressRefusal.HostNotAllowed, inner.Host, inner.Port, unread, stopping);
            return;
        }

        if (inner.Port != 80)
        {
            await DenyAsync(stream, source, EgressRefusal.PortNotAllowed, inner.Host, inner.Port, unread, stopping);
            return;
        }

        await ForwardApiAsync(tunnel, stream, client, source, inner, more, upstreamUri, stopping);
    }

    /// <summary>Checks the path of an API route request and sends it, rewritten, to the upstream; the answer goes back.</summary>
    private async Task ForwardApiAsync(Stream from, NetworkStream to, Socket client, AddressLease source, EgressRequest request, byte[] extra, Uri upstreamUri,
        CancellationToken stopping)
    {
        var unread = Unread.Of(request, extra, from, client);
        if (!ApiRoute.IsAllowedPath(request.PathAndQuery))
        {
            await DenyAsync(to, source, EgressRefusal.PathNotAllowed, request.Host, request.Port, unread, stopping);
            return;
        }

        IPAddress[] targets;
        try
        {
            targets = IPAddress.TryParse(upstreamUri.IdnHost, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(upstreamUri.IdnHost, stopping);
        }
        catch (SocketException)
        {
            targets = [];
        }

        // The upstream is orvano, at an address the denied ranges cover on purpose, so it is never checked against them.
        using var upstream = targets.Length == 0 ? null : await ConnectAsync(targets, upstreamUri.Port, stopping);
        if (upstream is null)
        {
            await RefuseAsync(to, 502, null, "the destination did not answer");
            await DrainAsync(unread, stopping);
            return;
        }

        // Every sandbox reaches orvano through this process: the executor's own address on the project's network tells them apart.
        var signed = SandboxSource.Write(_sourceKey, SubnetPool.Normalize(((IPEndPoint)client.LocalEndPoint!).Address), DateTimeOffset.UtcNow);
        metrics.EgressAllowed();
        logger.EgressApiRoute(source.ProjectId);
        await using var up = new NetworkStream(upstream, ownsSocket: false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        lifetime.CancelAfter(Settings.MaxTunnelLifetime);
        var idle = new IdleWatch(Settings.IdleTimeout, lifetime);
        await ForwardPlainAsync(from, to, client, up, ApiRoute.UpstreamHead(request, upstreamUri, signed), request.ContentLength, extra, idle, lifetime.Token);
    }

    /// <summary>
    /// Sends a plain request's head and its body by its one <c>Content-Length</c>, and copies the answer back as it comes:
    /// a <c>100 Continue</c> the client waits for, and an answer that comes before the body's end, pass at once.
    /// </summary>
    private async Task ForwardPlainAsync(
        Stream from, Stream to, Socket client, NetworkStream up, byte[] head, long contentLength, byte[] extra, IdleWatch idle, CancellationToken ct)
    {
        await up.WriteAsync(head, ct);
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var answer = CopyAnswerAsync(up, to, client, idle, ct);
        var body = SendBodyAsync(from, up, contentLength, extra, answer, idle, sending.Token);
        if (await Task.WhenAny(body, answer) == answer)
        {
            sending.CancelAfter(LingerLimit);
        }

        if (!await body && !answer.IsCompleted)
        {
            // The client left in its body: nobody waits for an answer.
            idle.Stop();
        }

        await answer;
    }

    /// <summary>
    /// Sends the body and answers whether the client sent all of it. Once the upstream takes no more, the rest is read and
    /// dropped: closing on a client that still sends would cost it the answer.
    /// </summary>
    private static async Task<bool> SendBodyAsync(
        Stream from, NetworkStream up, long length, byte[] extra, Task answer, IdleWatch idle, CancellationToken ct)
    {
        var taken = true;
        async Task SendAsync(ReadOnlyMemory<byte> bytes)
        {
            if (!taken || answer.IsCompleted)
            {
                return;
            }

            try
            {
                await up.WriteAsync(bytes, ct);
            }
            catch (IOException)
            {
                taken = false;
            }
        }

        return await TakeAsync(new PrefixedStream(extra, from), length, SendAsync, idle, ct);
    }

    /// <summary>Reads <paramref name="length"/> bytes the client sends and hands them on. Answers whether all of them came.</summary>
    private static async Task<bool> TakeAsync(Stream from, long length, Func<ReadOnlyMemory<byte>, Task> handOn, IdleWatch idle, CancellationToken ct)
    {
        try
        {
            var buffer = new byte[81920];
            while (length > 0)
            {
                var n = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), ct);
                if (n == 0)
                {
                    return false;
                }

                idle.Touch();
                await handOn(buffer.AsMemory(0, n));
                length -= n;
            }

            return true;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// After a refusal: ends the answer, then reads and drops what the client still sends, as after an early answer, since
    /// closing on it would cost it the refusal. The connection counts against its project's share until this ends.
    /// </summary>
    private async Task DrainAsync(Unread unread, CancellationToken stopping)
    {
        unread.Client.Shutdown(SocketShutdown.Send);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        lifetime.CancelAfter(LingerLimit);
        var idle = new IdleWatch(Settings.IdleTimeout, lifetime);
        await TakeAsync(unread.From, unread.Length, _ => Task.CompletedTask, idle, lifetime.Token);
        idle.Stop();
    }

    /// <summary>Drops what has already come from a client that is let go at once, and waits for nothing.</summary>
    private static void TakeArrived(Socket client)
    {
        try
        {
            client.Shutdown(SocketShutdown.Send);
            var buffer = new byte[81920];
            for (var i = 0; i < 16 && client.Available > 0; i++)
            {
                client.Receive(buffer);
            }
        }
        catch (SocketException)
        {
            // The client went away.
        }
    }

    /// <summary>Counts and logs a refusal, answers it, and lets the client finish what it sends.</summary>
    private async Task DenyAsync(
        Stream stream, AddressLease source, EgressRefusal refusal, string host, int port, Unread unread, CancellationToken stopping)
    {
        var reason = refusal switch
        {
            EgressRefusal.PortNotAllowed => "port_not_allowed",
            EgressRefusal.HostNotAllowed or EgressRefusal.HostMismatch or EgressRefusal.UserInfo => "host_not_allowed",
            EgressRefusal.AddressNotAllowed => "address_not_allowed",
            EgressRefusal.PathNotAllowed => "path_not_allowed",
            _ => null,
        };

        if (reason is null)
        {
            metrics.EgressDenied("bad_request");
            logger.EgressMalformed(source.ProjectId);
            await RefuseAsync(stream, 400, null, "bad request");
            await DrainAsync(unread, stopping);
            return;
        }

        metrics.EgressDenied(reason);
        logger.EgressDenied(source.ProjectId, host, port,
            refusal switch
            {
                EgressRefusal.HostMismatch => "host_header_mismatch",
                EgressRefusal.UserInfo => "user_info",
                _ => reason,
            });
        await RefuseAsync(stream, 403, reason, $"egress denied: {reason}");
        await DrainAsync(unread, stopping);
    }

    private static async Task RefuseAsync(Stream stream, int status, string? reason, string text)
    {
        var phrase = status switch { 400 => "Bad Request", 403 => "Forbidden", 502 => "Bad Gateway", _ => "Service Unavailable" };
        var body = Encoding.ASCII.GetBytes(text + "\n");
        var head = new StringBuilder()
            .Append("HTTP/1.1 ").Append(status).Append(' ').Append(phrase).Append("\r\n")
            .Append("Content-Type: text/plain\r\n")
            .Append("Content-Length: ").Append(body.Length).Append("\r\n")
            .Append(reason is null ? "" : $"Orvano-Egress-Denied: {reason}\r\n")
            .Append("Connection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
            await stream.WriteAsync(body);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            // The client went away.
        }
    }

    /// <summary>Reads up to the blank line; answers the head and any bytes read past it, or null for a head over the caps.</summary>
    private static async Task<(byte[]? Head, byte[] Extra)> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[EgressRequest.MaxHeadBytes + 4];
        var filled = 0;
        try
        {
            while (filled < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(filled), ct);
                if (n == 0)
                {
                    return (null, []);
                }

                filled += n;
                var end = buffer.AsSpan(0, filled).IndexOf("\r\n\r\n"u8);
                if (end >= 0)
                {
                    return (buffer[..end], buffer[(end + 4)..filled]);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return (null, []);
        }

        return (null, []);
    }

    /// <summary>The name lookup, a seam for the tests.</summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>> Lookup { get; init; } = Dns.GetHostAddressesAsync;

    /// <summary>How long a lookup, and the wait for a free place, may take.</summary>
    internal TimeSpan ResolveLimit { get; init; } = ResolveTimeout;

    internal async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        if (host.StartsWith('['))
        {
            return [IPAddress.Parse(host[1..^1])];
        }

        if (EgressHost.IsCanonicalIPv4(host))
        {
            return [IPAddress.Parse(host)];
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ResolveLimit);
        if (!await _resolves.WaitAsync(ResolveLimit, ct))
        {
            return [];
        }

        try
        {
            return await LookUpAsync(host, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ArgumentException)
        {
            // A name that does not resolve answers address_not_allowed, so a sandbox cannot learn which names exist.
            return [];
        }
    }

    // On Linux a lookup that has started does not look at its token, so the caller's wait does, and the lookup keeps its
    // place until it really ends: a sandbox never has more of them at work than there are places.
    private async Task<IPAddress[]> LookUpAsync(string host, CancellationToken ct)
    {
        try
        {
            return await Lookup(host, ct);
        }
        finally
        {
            _resolves.Release();
        }
    }

    private static async Task<Socket?> ConnectAsync(IReadOnlyList<IPAddress> targets, int port, CancellationToken ct)
    {
        foreach (var target in targets)
        {
            var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(target, port), timeout.Token);
                return socket;
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException)
            {
                socket.Dispose();
            }
        }

        return null;
    }

    private static async Task CopyAsync(Stream from, Stream to, Socket toSocket, IdleWatch idle, CancellationToken ct)
    {
        var buffer = new byte[81920];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer, ct)) > 0)
            {
                idle.Touch();
                await to.WriteAsync(buffer.AsMemory(0, n), ct);
            }

            toSocket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            idle.Stop();
        }
    }

    /// <summary>
    /// Copies the upstream's answer to the client. An upstream that answers early closes on a body it did not read, which
    /// arrives here as a reset: that ends the answer like a close does, and never the body the client still sends.
    /// </summary>
    private static async Task CopyAnswerAsync(NetworkStream up, Stream to, Socket client, IdleWatch idle, CancellationToken ct)
    {
        var buffer = new byte[81920];
        try
        {
            while (true)
            {
                int n;
                try
                {
                    n = await up.ReadAsync(buffer, ct);
                }
                catch (IOException)
                {
                    n = 0;
                }

                if (n == 0)
                {
                    break;
                }

                idle.Touch();
                await to.WriteAsync(buffer.AsMemory(0, n), ct);
            }

            client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            idle.Stop();
        }
    }

    /// <summary>Every subnet of every interface the executor has (it covers orvano's and the proxy's networks), the
    /// sandbox pool, refreshed every few seconds as project networks come and go.</summary>
    private IReadOnlyList<IPNetwork> AlwaysDenied()
    {
        if (DateTimeOffset.UtcNow - _ownSubnets.At < TimeSpan.FromSeconds(5))
        {
            return _ownSubnets.Networks;
        }

        var list = new List<IPNetwork> { SubnetPool.Parse(options.Value.Sandbox.SubnetPool).Network };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.PrefixLength > 0)
                {
                    list.Add(new IPNetwork(Mask(unicast.Address, unicast.PrefixLength), unicast.PrefixLength));
                }
            }
        }

        if (Uri.TryCreate(options.Value.Docker.Url, UriKind.Absolute, out var docker))
        {
            try
            {
                list.AddRange(Dns.GetHostAddresses(docker.Host).Select(a => new IPNetwork(a, a.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)));
            }
            catch (SocketException)
            {
                // Not resolvable now; the interface subnets still cover its network.
            }
        }

        _ownSubnets = (list, DateTimeOffset.UtcNow);
        return list;
    }

    private static IPAddress Mask(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bits = Math.Clamp(prefix - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xff << (8 - bits));
        }

        return new IPAddress(bytes);
    }

    /// <summary>What a client may still send on a connection that was refused.</summary>
    private readonly record struct Unread(Stream From, Socket Client, long Length)
    {
        /// <summary>The rest of a request: its body, or for a <c>CONNECT</c> whatever comes, which has no length.</summary>
        public static Unread Of(EgressRequest request, byte[] extra, Stream from, Socket client) =>
            new(new PrefixedStream(extra, from), client, request.IsConnect ? long.MaxValue : request.ContentLength);

        /// <summary>All that comes after a head that says no length. A client that did not even send its head in time gets no more.</summary>
        public static Unread ToTheEnd(Stream from, Socket client, CancellationTokenSource headTimeout) =>
            new(from, client, headTimeout.IsCancellationRequested ? 0 : long.MaxValue);
    }

    /// <summary>Cancels a tunnel after <c>Egress:IdleTimeout</c> with no bytes either way.</summary>
    private sealed class IdleWatch
    {
        private readonly TimeSpan _limit;
        private readonly CancellationTokenSource _cts;
        private long _last = Environment.TickCount64;

        public IdleWatch(TimeSpan limit, CancellationTokenSource lifetime)
        {
            _limit = limit;
            _cts = lifetime;
            _ = WatchAsync();
        }

        public void Touch() => Interlocked.Exchange(ref _last, Environment.TickCount64);

        public void Stop()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The tunnel already ended.
            }
        }

        private async Task WatchAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _cts.Token);
                    if (Environment.TickCount64 - Interlocked.Read(ref _last) > _limit.TotalMilliseconds)
                    {
                        await _cts.CancelAsync();
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                // The tunnel ended.
            }
        }
    }
}
