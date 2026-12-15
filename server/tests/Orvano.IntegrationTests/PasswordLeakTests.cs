using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// No password secret leaks (spec 0018, AC-16): with <c>Debug</c> logs, across every password flow and the breach check
/// clean, breached and unavailable, no log, problem body, platform row or recorded trace span holds a password, a hash,
/// a SHA-1 or its prefix, an email token, a token hash or a link, and no audit row holds an end user email.
/// </summary>
public sealed class PasswordLeakTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string First = "first quiet harbor 41";
    private const string Second = "second amber lantern 52";
    private const string Third = "third silver orchard 63";
    private const string Wrong = "wrong copper meadow 74";
    private const string Breached = "breached velvet canyon 85";
    private const string Fallback = "fallback granite river 96";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_password_hash_token_or_link_reaches_a_log_a_body_a_row_or_a_span()
    {
        using var range = new RangeServer(Breached);
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Debug",
            ["Auth:BreachedPasswords:Enabled"] = "true",
            ["Auth:BreachedPasswords:RangeUrl"] = range.Url,
        }, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var plain = NewEmail();
        var unknown = NewEmail();
        var bodies = new StringBuilder();
        var hashes = new List<string>();
        var rows = new StringBuilder();
        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var response = await client.SendAsync(request, Cancel);
            bodies.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
            return response;
        }

        async Task KeepHashesAsync()
        {
            hashes.AddRange(await ColumnAsync(owner, "SELECT password_hash FROM auth.users WHERE password_hash IS NOT NULL", Cancel));
            hashes.AddRange(await ColumnAsync(owner, "SELECT encode(token_hash, 'hex') FROM auth.email_tokens", Cancel));
            rows.AppendLine(await ScalarAsync<string>(owner, "SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM core.jobs t", Cancel));
        }

        // Sign up: breached, with the range down (fail open), plain and with a verification link.
        await ApiTestHost.ProblemAsync(await SendAsync(SignUp(project, email, Breached)), HttpStatusCode.BadRequest, "request.validation_failed");
        range.Down = true;
        await JsonAsync(await SendAsync(SignUp(project, plain, Fallback)), HttpStatusCode.Created, Cancel);
        range.Down = false;
        var signedUp = UserOf(await JsonAsync(await SendAsync(SignUp(project, email, First, AppUrl)), HttpStatusCode.Created, Cancel));
        await KeepHashesAsync();
        var verifyLink = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);

        // Sign in, failed and good; resend; verify.
        await ApiTestHost.ProblemAsync(await SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = Wrong })), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await JsonAsync(await SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = First })), HttpStatusCode.Created, Cancel);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(WithUser(HttpMethod.Post, "/v1/auth/email/verification", signedUp.AccessToken, project, new { redirect_url = AppUrl }))).StatusCode);
        await JsonAsync(await SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/email/verify", project, new { token = TokenOf(verifyLink) })), HttpStatusCode.OK, Cancel);

        // Recovery for a known and an unknown email, then the reset.
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(Recover(project, email))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(Recover(project, unknown))).StatusCode);
        await KeepHashesAsync();
        var resetLink = await host.LinkToAsync(mailpit.Mailpit, email, Cancel, count: 2);
        var reset = UserOf(await JsonAsync(await SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token = TokenOf(resetLink), password = Second })), HttpStatusCode.Created, Cancel));
        await KeepHashesAsync();

        // Change.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(WithUser(HttpMethod.Post, "/v1/auth/password/change", reset.AccessToken, project,
            new { current_password = Second, new_password = Third }))).StatusCode);
        await KeepHashesAsync();
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Relay().RelayOnceAsync(Cancel);

        foreach (var table in new[] { "core.outbox_events", "core.events", "core.audit_events", "core.jobs", "core.idempotency_keys" })
        {
            rows.AppendLine(await ScalarAsync<string>(owner, $"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t", Cancel));
        }

        // The range was asked for every new password, so the check really ran; and an untouched request is a recorded span.
        Assert.True(range.Paths.Count >= 5, $"The range was asked {range.Paths.Count} times.");
        using (var control = new HttpClient())
        {
            using var _ = await control.GetAsync(new Uri(range.Url + "CONTROL"), Cancel);
        }

        // The span scrubber (spec 0093) cuts url.full to its origin, so the control span is the one to the range's port.
        var rangePort = new Uri(range.Url).Port.ToString(CultureInfo.InvariantCulture);
        Assert.Contains(spans, s => s.Recorded && s.DisplayName.StartsWith("GET", StringComparison.Ordinal)
            && Convert.ToString(s.GetTagItem("server.port"), CultureInfo.InvariantCulture) == rangePort);

        var secrets = new List<string> { First, Second, Third, Wrong, Breached, Fallback, verifyLink, resetLink, TokenOf(verifyLink), TokenOf(resetLink) };
        foreach (var password in new[] { First, Second, Third, Wrong, Breached, Fallback })
        {
            var sha1 = FakeRangeHandler.Sha1Of(password);
            secrets.AddRange([sha1, sha1[..5], sha1[5..], sha1.ToLowerInvariant()]);
        }

        secrets.AddRange(hashes.Distinct(StringComparer.Ordinal));
        Assert.True(hashes.Count >= 6, "The hashes were read.");
        var recorded = string.Join(Environment.NewLine, spans.Where(s => s.Recorded).Select(s => s.DisplayName + " " + Tags(s)));
        var haystacks = new Dictionary<string, string>
        {
            ["logs"] = host.Logs.AllText,
            ["bodies"] = bodies.ToString(),
            ["rows"] = rows.ToString(),
            ["spans"] = recorded,
        };
        Assert.Contains("signed up", haystacks["logs"], StringComparison.OrdinalIgnoreCase);
        foreach (var (where, text) in haystacks)
        {
            foreach (var secret in secrets)
            {
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"The {where} hold a secret ({secret.Length} characters).");
            }
        }

        // No recorded span names the range path, and no audit row holds an end user email.
        Assert.DoesNotContain("/range/", recorded.Replace(range.Url + "CONTROL", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        var audit = await ScalarAsync<string>(owner, "SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM core.audit_events t", Cancel);
        foreach (var address in new[] { email, plain, unknown })
        {
            Assert.DoesNotContain(address, audit, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static HttpRequestMessage SignUp(string project, string email, string password, string? redirectUrl = null) =>
        Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, redirectUrl is null ? new { email, password } : new { email, password, redirect_url = redirectUrl });

    private static HttpRequestMessage Recover(string project, string email) =>
        Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl });

    private static string Tags(Activity span) => string.Join(" ", span.TagObjects.Select(t => $"{t.Key}={t.Value}"));

    /// <summary>
    /// A real range server on the loopback, so the host's HTTP client makes real trace spans (a fake handler makes none).
    /// It lists <c>listed</c>, answers <c>503</c> while <see cref="Down"/>, and keeps the paths it was asked for.
    /// </summary>
    private sealed class RangeServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _listed;

        public RangeServer(string listed)
        {
            _listed = FakeRangeHandler.Sha1Of(listed);
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/range/";
            }

            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public string Url { get; }

        public bool Down { get; set; }

        public ConcurrentQueue<string> Paths { get; } = new();

        public void Dispose() => _listener.Close();

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                var prefix = context.Request.Url!.AbsolutePath[(context.Request.Url.AbsolutePath.LastIndexOf('/') + 1)..];
                Paths.Enqueue(prefix);
                if (Down)
                {
                    context.Response.StatusCode = 503;
                    context.Response.Close();
                    continue;
                }

                var body = Encoding.UTF8.GetBytes(prefix == _listed[..5]
                    ? $"{_listed[5..]}:42\r\n00000000000000000000000000000000000:0"
                    : "00000000000000000000000000000000000:0");
                context.Response.ContentType = "text/plain";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }
    }
}
