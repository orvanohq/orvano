using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Orvano.Modules.Sites.Setup;

namespace Orvano.UnitTests.Sites;

/// <summary>
/// The real probe transport against a local TLS listener (spec 0091, AC-7, AC-8 and AC-10): what the handshake records
/// for a trusted chain, a self signed certificate, a name mismatch and an expired certificate; another answer; a redirect
/// that is never followed; a body read only to 256 bytes; and a request that carries nothing but the probe.
/// </summary>
public sealed class ProbeTransportTests : IAsyncLifetime
{
    private const string Host = "orvano.test";
    private const string ServerUsage = "1.3.6.1.5.5.7.3.1";
    private const string Answer = "aW5zdGFuY2UtYW5zd2VyLWZvci10aGUtbm9uY2UtMDAw";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private readonly X509Certificate2 _root = Root("Orvano Test Root");
    private readonly List<IAsyncDisposable> _listeners = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var listener in _listeners)
        {
            await listener.DisposeAsync();
        }

        _root.Dispose();
    }

    [Fact]
    public async Task A_chain_to_a_trusted_root_with_the_right_name_records_no_errors_and_the_issuer()
    {
        using var leaf = Leaf(_root, Host, Now.AddDays(-1), Now.AddDays(60));
        var listener = Listen(leaf, _ => Http("200 OK", Answer));

        var exchange = await Trusting().GetAsync(Target(listener), "/setup/probe/n", Ct);

        Assert.True(exchange.Answered);
        Assert.Equal(Answer, exchange.Body);
        var certificate = Assert.IsType<ProbeCertificate>(exchange.Certificate);
        Assert.Equal(SslPolicyErrors.None, certificate.Errors);
        Assert.False(certificate.TimeInvalid);
        Assert.Equal("Orvano Test CA", certificate.IssuerOrganization);
        Assert.Equal("Orvano Test Root", certificate.IssuerName);
        Assert.Equal(leaf.NotAfter.ToUniversalTime(), certificate.NotAfter!.Value.UtcDateTime);
    }

    [Fact]
    public async Task A_self_signed_certificate_is_still_read_but_records_a_chain_error()
    {
        using var self = Root("Self Signed", Host);
        var listener = Listen(self, _ => Http("200 OK", Answer));

        var exchange = await new HttpProbeTransport().GetAsync(Target(listener), "/setup/probe/n", Ct);

        Assert.True(exchange.Answered);
        Assert.Equal(Answer, exchange.Body);
        Assert.True(exchange.Certificate!.Errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public async Task A_certificate_for_another_name_records_a_name_mismatch_only()
    {
        using var leaf = Leaf(_root, "other.test", Now.AddDays(-1), Now.AddDays(60));
        var listener = Listen(leaf, _ => Http("200 OK", Answer));

        var exchange = await Trusting().GetAsync(Target(listener), "/setup/probe/n", Ct);

        Assert.Equal(SslPolicyErrors.RemoteCertificateNameMismatch, exchange.Certificate!.Errors);
    }

    [Fact]
    public async Task An_expired_certificate_records_a_chain_error_and_time_invalid()
    {
        using var leaf = Leaf(_root, Host, Now.AddDays(-90), Now.AddDays(-1));
        var listener = Listen(leaf, _ => Http("200 OK", Answer));

        var exchange = await Trusting().GetAsync(Target(listener), "/setup/probe/n", Ct);

        Assert.True(exchange.Certificate!.Errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(exchange.Certificate.TimeInvalid);
        Assert.True(exchange.Certificate.NotAfter < Now);
    }

    [Fact]
    public async Task A_certificate_made_for_clients_only_records_a_chain_error()
    {
        using var leaf = Leaf(_root, Host, Now.AddDays(-1), Now.AddDays(60), usage: "1.3.6.1.5.5.7.3.2");
        var listener = Listen(leaf, _ => Http("200 OK", Answer));

        var exchange = await Trusting().GetAsync(Target(listener), "/setup/probe/n", Ct);

        Assert.Equal(SslPolicyErrors.RemoteCertificateChainErrors, exchange.Certificate!.Errors);
    }

    [Fact]
    public void An_issuer_with_several_values_in_one_part_is_still_read()
    {
        // O=Orvano Test CA, then one part that holds both OU=Unit and L=Town, then CN=Orvano Test Root.
        var name = new AsnWriter(AsnEncodingRules.DER);
        using (name.PushSequence())
        {
            Part(name, ("2.5.4.10", "Orvano Test CA"));
            Part(name, ("2.5.4.11", "Unit"), ("2.5.4.7", "Town"));
            Part(name, ("2.5.4.3", "Orvano Test Root"));
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest(new X500DistinguishedName(name.Encode()), key, HashAlgorithmName.SHA256).CreateSelfSigned(Now.AddDays(-1), Now.AddDays(1));

        var read = HttpProbeTransport.Read(certificate, null, SslPolicyErrors.None);

        Assert.Equal("Orvano Test CA", read.IssuerOrganization);
        Assert.Equal("Orvano Test Root", read.IssuerName);

        static void Part(AsnWriter writer, params (string Oid, string Value)[] values)
        {
            using (writer.PushSetOf())
            {
                foreach (var (oid, value) in values)
                {
                    using (writer.PushSequence())
                    {
                        writer.WriteObjectIdentifier(oid);
                        writer.WriteCharacterString(UniversalTagNumber.UTF8String, value);
                    }
                }
            }
        }
    }

    [Fact]
    public async Task The_probe_reaches_this_instance_only_on_the_expected_answer_through_the_real_transport()
    {
        using var leaf = Leaf(_root, Host, Now.AddDays(-1), Now.AddDays(60));
        var nonce = SetupProbe.NewNonce();
        var ours = Listen(leaf, request => request.StartsWith($"GET {SetupProbe.PathOf(nonce)} HTTP/1.1", StringComparison.Ordinal)
            ? Http("200 OK", Answer + "\n")
            : Http("404 Not Found", ""));
        var theirs = Listen(leaf, _ => Http("200 OK", "<html>another server</html>"));
        var probe = new InstanceProbe(Trusting()) { ProbeLoopbackForTests = true };

        var reached = await probe.ProbeAsync(Target(ours), nonce, Answer, Ct);
        var other = await probe.ProbeAsync(Target(theirs), nonce, Answer, Ct);

        Assert.Equal(ProbeVerdict.Reached, reached.Verdict);
        Assert.Equal(SslPolicyErrors.None, reached.Certificate!.Errors);
        Assert.Equal(ProbeVerdict.Other, other.Verdict);
        Assert.Null(other.Certificate);
    }

    [Fact]
    public async Task Without_the_test_hook_a_loopback_listener_is_never_contacted()
    {
        using var leaf = Leaf(_root, Host, Now.AddDays(-1), Now.AddDays(60));
        var listener = Listen(leaf, _ => Http("200 OK", Answer));

        var result = await new InstanceProbe(Trusting()).ProbeAsync(Target(listener), SetupProbe.NewNonce(), Answer, Ct);

        Assert.Equal(ProbeVerdict.Loopback, result.Verdict);
        Assert.Equal(0, listener.Connections);
    }

    [Fact]
    public async Task A_redirect_is_never_followed()
    {
        using var leaf = Leaf(_root, Host, Now.AddDays(-1), Now.AddDays(60));
        var elsewhere = Listen(leaf, _ => Http("200 OK", Answer));
        var listener = Listen(leaf, _ => Http("302 Found", "moved", $"Location: https://{Host}:{elsewhere.Port}/setup/probe/n\r\n"));

        var exchange = await Trusting().GetAsync(Target(listener), "/setup/probe/n", Ct);

        Assert.True(exchange.Answered);
        Assert.Equal("moved", exchange.Body);
        await Task.Delay(200, Ct);
        Assert.Equal(0, elsewhere.Connections);
    }

    [Fact]
    public async Task At_most_256_bytes_of_the_body_are_read()
    {
        using var leaf = Leaf(_root, Host, Now.AddDays(-1), Now.AddDays(60));
        var listener = Listen(leaf, _ => Http("200 OK", new string('a', 100_000)));

        var exchange = await Trusting().GetAsync(Target(listener), "/setup/probe/n", Ct);

        Assert.Equal(HttpProbeTransport.MaxBodyBytes, exchange.Body!.Length);
    }

    [Fact]
    public async Task The_request_is_one_plain_get_with_the_name_as_sni_and_host_and_no_trace_cookie_or_credential()
    {
        using var leaf = Leaf(_root, Host, Now.AddDays(-1), Now.AddDays(60));
        var listener = Listen(leaf, _ => Http("200 OK", Answer));
        using var tracing = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(tracing);
        using var source = new ActivitySource("probe-test");
        using var activity = source.StartActivity("parent");
        Assert.NotNull(activity);

        await Trusting().GetAsync(Target(listener), "/setup/probe/n", Ct);

        var (request, sni) = Assert.Single(listener.Requests);
        Assert.Equal(Host, sni);
        var lines = request.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("GET /setup/probe/n HTTP/1.1", lines[0]);
        var headers = lines.Skip(1).Select(line => line.Split(':', 2)[0].Trim().ToLowerInvariant()).ToList();
        Assert.Contains($"Host: {Host}:{listener.Port}", lines);
        Assert.Contains("User-Agent: Orvano-Setup-Check/1", lines);
        Assert.DoesNotContain("traceparent", headers);
        Assert.DoesNotContain("cookie", headers);
        Assert.DoesNotContain("authorization", headers);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpProbeTransport Trusting() => new() { TrustRootsForTests = [_root] };

    private static ProbeTarget Target(TlsListener listener) => new(IPAddress.Loopback, listener.Port, Host);

    private TlsListener Listen(X509Certificate2 certificate, Func<string, byte[]> respond)
    {
        var listener = new TlsListener(certificate, respond);
        _listeners.Add(listener);
        return listener;
    }

    private static byte[] Http(string status, string body, string extraHeaders = "") => Encoding.ASCII.GetBytes(
        $"HTTP/1.1 {status}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n{extraHeaders}\r\n{body}");

    private static X509Certificate2 Root(string commonName, string? dnsName = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={commonName}, O={(dnsName is null ? "Orvano Test CA" : "Self")}", key, HashAlgorithmName.SHA256);
        if (dnsName is null)
        {
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            using var root = request.CreateSelfSigned(Now.AddDays(-365), Now.AddDays(365));
            return Reload(root);
        }

        AddServerExtensions(request, dnsName);
        using var self = request.CreateSelfSigned(Now.AddDays(-1), Now.AddDays(60));
        return Reload(self);
    }

    private static X509Certificate2 Leaf(X509Certificate2 issuer, string dnsName, DateTimeOffset notBefore, DateTimeOffset notAfter,
        string usage = ServerUsage)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={dnsName}", key, HashAlgorithmName.SHA256);
        AddServerExtensions(request, dnsName, usage);
        using var certificate = request.Create(issuer, notBefore, notAfter, RandomNumberGenerator.GetBytes(16));
        using var withKey = certificate.CopyWithPrivateKey(key);
        return Reload(withKey);
    }

    private static void AddServerExtensions(CertificateRequest request, string dnsName, string usage = ServerUsage)
    {
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(dnsName);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
    }

    // A certificate made in memory is loaded again from PKCS #12, so every platform's TLS server can use its key.
    private static X509Certificate2 Reload(X509Certificate2 certificate) =>
        X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx, "test"), "test");

    /// <summary>A TLS listener on a loopback port that answers each connection once and records what it was sent.</summary>
    private sealed class TlsListener : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly X509Certificate2 _certificate;
        private readonly Func<string, byte[]> _respond;
        private readonly Task _loop;
        private int _connections;

        public TlsListener(X509Certificate2 certificate, Func<string, byte[]> respond)
        {
            _certificate = certificate;
            _respond = respond;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = AcceptAsync();
        }

        public int Port { get; }

        public int Connections => Volatile.Read(ref _connections);

        public ConcurrentQueue<(string Request, string Sni)> Requests { get; } = new();

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }

            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                _ = AnswerAsync(client);
            }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                    var received = new StringBuilder();
                    var buffer = new byte[1024];
                    while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await tls.ReadAsync(buffer, _stop.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    var request = received.ToString();
                    Requests.Enqueue((request, tls.TargetHostName));
                    await tls.WriteAsync(_respond(request), _stop.Token);
                    await tls.FlushAsync(_stop.Token);
                }
                catch (Exception exception) when (exception is IOException or AuthenticationException or OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    // The client may hang up early (the 256 byte cap) or refuse nothing: either way the test reads its own side.
                }
            }
        }
    }
}
