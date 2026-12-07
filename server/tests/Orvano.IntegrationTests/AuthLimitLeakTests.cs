using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// No auth limit refusal leaks an email or a forwarding key (spec 0026, AC-19): with <c>Debug</c> logs, across refusals
/// per address and per email and a forwarded sign in, no log line or problem body holds the email or the key; a refusal
/// logs one <c>Warning</c> per limit and project a minute naming the limit, the project and the address; and
/// <c>orvano.auth.limit_refusals</c> counts each refusal by <c>limit</c>.
/// </summary>
public sealed class AuthLimitLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Email = "Leak.Probe@Example.com";
    private const string Peer = "10.30.0.1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Refusals_log_once_a_minute_without_the_email_or_the_forwarding_key_and_count_by_limit()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.auth.limit_refusals")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Debug",
            ["Auth:Limits:Enabled"] = "true",
            ["Auth:Limits:Defaults:SignInPerIp:Max"] = "1",
            ["Auth:Limits:Defaults:EmailPerEmail:Max"] = "1",
        }, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);
        var (_, forwarding) = await client.CreateKeyAsync(admin, project, Cancel, scopes: [ApiScopes.AuthForwardClientIp], name: "Next.js");
        await client.SignUpAsync(project, Email, Cancel);

        var problems = new StringBuilder();
        async Task<HttpStatusCode> SendAsync(HttpRequestMessage request)
        {
            using var response = await client.SendAsync(request, Cancel);
            if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
            {
                problems.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
            }

            return response.StatusCode;
        }

        HttpRequestMessage SignIn(string peer) =>
            Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = Email, password = UserPassword }, peer);

        // Per address: the first sign in passes, the next three are refused, which logs one warning.
        Assert.Equal(HttpStatusCode.Created, await SendAsync(SignIn(Peer)));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(SignIn(Peer)));
        }

        // Per email: two sends to one email from two addresses; no SMTP, so the first answers 409 after counting.
        foreach (var (peer, status) in new[] { ("10.30.0.2", HttpStatusCode.Conflict), ("10.30.0.3", HttpStatusCode.TooManyRequests) })
        {
            var send = SendMagicLink(project, Email);
            send.Headers.Add(ApiTestHost.PeerHeader, peer);
            Assert.Equal(status, await SendAsync(send));
        }

        // A forwarded sign in from a fresh address passes; the forwarded address is now spent too.
        foreach (var status in new[] { HttpStatusCode.Created, HttpStatusCode.TooManyRequests })
        {
            var forwarded = SignIn("10.30.0.4");
            forwarded.Headers.TryAddWithoutValidation(ApiHeaders.ForwardingKey, forwarding);
            forwarded.Headers.TryAddWithoutValidation(ApiHeaders.ClientIp, "203.0.113.40");
            Assert.Equal(status, await SendAsync(forwarded));
        }

        var logs = host.Logs.AllText;
        foreach (var (where, text) in new Dictionary<string, string> { ["logs"] = logs, ["problem bodies"] = problems.ToString() })
        {
            Assert.False(text.Contains(Email, StringComparison.OrdinalIgnoreCase), $"The {where} hold the email.");
            Assert.False(text.Contains(forwarding, StringComparison.Ordinal), $"The {where} hold the forwarding key.");
        }

        var warnings = host.Logs.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("auth limit", StringComparison.Ordinal)).ToList();
        var byAddress = Assert.Single(warnings, e => e.Message.Contains("sign_in_per_ip", StringComparison.Ordinal));
        Assert.Contains(project, byAddress.Message, StringComparison.Ordinal);
        Assert.Contains(Peer, byAddress.Message, StringComparison.Ordinal);
        var byEmail = Assert.Single(warnings, e => e.Message.Contains("email_per_email", StringComparison.Ordinal));
        Assert.Contains(project, byEmail.Message, StringComparison.Ordinal);

        // A listener hears every host in the process: each series was measured at least once.
        Assert.Contains("orvano.auth.limit_refusals limit=sign_in_per_ip", measured);
        Assert.Contains("orvano.auth.limit_refusals limit=email_per_email", measured);
    }
}
