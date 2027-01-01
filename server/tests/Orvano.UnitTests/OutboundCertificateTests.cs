using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Outbound;
using Orvano.Modules.Ai;
using Orvano.Modules.Ai.OAuth;
using Orvano.Modules.Email;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Sites.Setup;
using Orvano.Modules.Webhooks;
using Orvano.Modules.Webhooks.Delivery;

namespace Orvano.UnitTests;

/// <summary>
/// Checking a server's certificate opens no connection of its own (SR-34): every client that connects to an address a
/// tenant, a caller or a DNS record chose judges only the certificates the server sent. Each test meets a server that
/// leaves out its intermediate certificate, whose leaf names a local HTTP listener as the place to get it, and that
/// listener must stay unasked (counted on Linux). <c>OutboundTlsAllowListTests</c> holds every client to the same rule.
/// </summary>
public sealed class OutboundCertificateTests : IAsyncLifetime
{
    private const string Host = "orvano.test";
    private readonly IssuerListener _issuer = new();
    private readonly IncompleteTlsServer _server;

    public OutboundCertificateTests() => _server = new IncompleteTlsServer(_issuer.Url);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        await _issuer.DisposeAsync();
    }

    [Fact]
    public async Task A_client_without_the_policy_asks_for_the_missing_issuer()
    {
        using var handler = new SocketsHttpHandler { ConnectCallback = new GuardedConnector(Loopback, new LoopbackDns(), null).ConnectAsync };
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri($"https://{Host}:{_server.Port}/"), Ct));

        Assert.NotEqual(0, _issuer.Requests);
    }

    [Fact]
    public async Task A_webhook_refuses_the_server_and_asks_for_nothing()
    {
        using var sender = new WebhookSender(new WebhookGuard(Loopback, false), new LoopbackDns(), Options.Create(new WebhooksOptions()));

        var result = await sender.SendAsync(new WebhookRequest(new Uri($"https://{Host}:{_server.Port}/hook"), "msg_1", 1, "v1,x", "{}"u8.ToArray(), []), Ct);

        Assert.Equal("tls_failed", result.Outcome.Error);
        await AssertNothingAskedAsync();
    }

    [Fact]
    public async Task A_client_metadata_fetch_refuses_the_server_and_asks_for_nothing()
    {
        var options = new AiOptions();
        options.OAuth.AllowLocalClientMetadata = true;
        await using var database = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1");
        using var meters = new Meters();
        using var fetcher = new ClientMetadataFetcher(database, new LoopbackDns(), null!, new FixedOptions<AiOptions>(options), new AiMetrics(meters), TimeProvider.System,
            NullLogger<ClientMetadataFetcher>.Instance);

        Assert.Null(await fetcher.FetchAsync($"https://{Host}:{_server.Port}/client.json", TimeSpan.FromSeconds(20), Ct));

        await AssertNothingAskedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_smtp_connection_refuses_the_server_and_asks_for_nothing(bool startTls)
    {
        _server.StartTls = startTls;
        var options = new EmailOptions();
        options.Smtp.AllowPrivateHosts = true;
        var sender = new SmtpSender(Options.Create(options), new SmtpCertificateTrust(), new LoopbackDns(), null!);

        var failure = await sender.ProbeAsync(new SmtpEndpoint("127.0.0.1", _server.Port, startTls ? SmtpSecurity.StartTls : SmtpSecurity.Tls, null, null), Ct);

        Assert.True(failure!.Tls, failure.Text);
        await AssertNothingAskedAsync();
    }

    [Fact]
    public async Task The_setup_probe_records_the_incomplete_chain_and_asks_for_nothing()
    {
        var exchange = await new HttpProbeTransport().GetAsync(new ProbeTarget(IPAddress.Loopback, _server.Port, Host), "/setup/probe/n", Ct);

        Assert.True(exchange.Certificate!.Errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors));
        await AssertNothingAskedAsync();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OutboundAddressRule Loopback { get; } = new([IPNetwork.Parse("127.0.0.0/8")]);

    private async Task AssertNothingAskedAsync()
    {
        Assert.NotEqual(0, _server.Handshakes);
        await Task.Delay(200, Ct);

        // On macOS the system's own TLS library asks during the handshake, before .NET checks anything, and has no switch.
        // Orvano's servers and CI run on Linux, where nothing may ask.
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Equal(0, _issuer.Requests);
        }
    }

    private sealed class LoopbackDns : IOutboundDns
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
    }

    private sealed class FixedOptions<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class Meters : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose() => _meters.ForEach(meter => meter.Dispose());
    }

    /// <summary>The place the leaf says its issuer's certificate is: counts every connection and has nothing to give.</summary>
    private sealed class IssuerListener : LocalServer
    {
        private int _requests;

        public string Url => $"http://127.0.0.1:{Port}/issuer.cer";

        public int Requests => Volatile.Read(ref _requests);

        protected override async Task ServeAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cancellationToken);
        }
    }

    /// <summary>A TLS server, on connect or after <c>STARTTLS</c>, that sends its leaf and not the intermediate that signed it.</summary>
    private sealed class IncompleteTlsServer(string issuerUrl) : LocalServer
    {
        private readonly X509Certificate2 _leaf = Leaf(issuerUrl);
        private int _handshakes;

        public bool StartTls { get; set; }

        public int Handshakes => Volatile.Read(ref _handshakes);

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            _leaf.Dispose();
        }

        protected override async Task ServeAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            if (StartTls)
            {
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1, leaveOpen: true);
                await stream.WriteAsync("220 test\r\n"u8.ToArray(), cancellationToken);
                await reader.ReadLineAsync(cancellationToken);
                await stream.WriteAsync("250-test\r\n250 STARTTLS\r\n"u8.ToArray(), cancellationToken);
                await reader.ReadLineAsync(cancellationToken);
                await stream.WriteAsync("220 go\r\n"u8.ToArray(), cancellationToken);
            }

            Interlocked.Increment(ref _handshakes);
            await using var tls = new SslStream(stream);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = SslStreamCertificateContext.Create(_leaf, null, offline: true) }, cancellationToken);
            var buffer = new byte[4096];
            if (await tls.ReadAsync(buffer, cancellationToken) > 0)
            {
                await tls.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), cancellationToken);
            }
        }

        private static X509Certificate2 Leaf(string issuerUrl)
        {
            var now = DateTimeOffset.UtcNow;
            using var issuerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var issuerRequest = new CertificateRequest("CN=Orvano Test Intermediate", issuerKey, HashAlgorithmName.SHA256);
            issuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var issuer = issuerRequest.CreateSelfSigned(now.AddDays(-2), now.AddDays(90));

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={Host}", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(Host);
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, [issuerUrl]));
            using var certificate = request.Create(issuer, now.AddDays(-1), now.AddDays(60), RandomNumberGenerator.GetBytes(16));
            using var withKey = certificate.CopyWithPrivateKey(key);
            return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx, "test"), "test");
        }
    }

    private abstract class LocalServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        protected LocalServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public virtual async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }

        protected abstract Task ServeAsync(NetworkStream stream, CancellationToken cancellationToken);

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    _ = AnswerAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await ServeAsync(client.GetStream(), _stop.Token);
                }
                catch (Exception)
                {
                    // The client hangs up when it refuses the certificate; each test reads its own side.
                }
            }
        }
    }
}
