// Request bodies are written inline so each call reads as the client sends it.
#pragma warning disable CA1861

using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using static Orvano.IntegrationTests.AgentOAuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0063: no handle, code, verifier or token, nor a hash of one, leaves the flow (AC-20), and the metrics are recorded.</summary>
public sealed class AgentOAuthHygieneTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string LocalOrigin = "https://localhost";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static IEnumerable<string> FormsOf(string secret)
    {
        yield return secret;
        foreach (var hash in new[] { SHA256.HashData(Encoding.UTF8.GetBytes(secret)), Base64Url.IsValid(secret) ? SHA256.HashData(Base64Url.DecodeFromChars(secret)) : [] }
            .Where(h => h.Length > 0))
        {
            yield return Convert.ToHexStringLower(hash);
            yield return Convert.ToBase64String(hash);
            yield return Base64Url.EncodeToString(hash);
        }
    }

    // covers: AC-20
    [Fact]
    public async Task No_secret_or_its_hash_reaches_a_log_a_trace_a_body_an_event_an_audit_row_a_job_or_an_idempotency_record()
    {
        var measured = new ConcurrentBag<string>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.ai.oauth.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        meters.Start();

        var traced = new ConcurrentQueue<string>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => traced.Enqueue(a.DisplayName + " " + string.Join(' ', a.TagObjects.Select(t => $"{t.Key}={t.Value}"))),
        };
        ActivitySource.AddActivityListener(activities);

        await using var stub = new WebhookReceiver();
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Debug",
            ["Api:PublicUrl"] = LocalOrigin,
            ["Ai:OAuth:AllowLocalClientMetadata"] = "true",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var bodies = new StringBuilder();
        var locations = new StringBuilder();
        var secrets = new List<string>();

        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            var response = await client.SendAsync(request, Cancel);
            bodies.Append(await response.Content.ReadAsStringAsync(Cancel)).Append('\n');
            locations.Append(response.Headers.Location).Append('\n');
            return response;
        }

        // A CIMD client, read once; a registered one; a refused registration and authorize.
        var cimd = stub.Url("/client.json");
        stub.Next(200, body: Encoding.UTF8.GetBytes($$"""{"client_id":"{{cimd}}","client_name":"Cursor","redirect_uris":["{{RedirectUri}}"]}"""),
            headers: [("Content-Type", "application/json")]);
        var registered = await client.RegisterAsync(Cancel);
        using (await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/oauth/register") { Content = new StringContent("{}", Encoding.UTF8, "application/json") }))
        {
        }

        using (await SendAsync(new HttpRequestMessage(HttpMethod.Get, AuthorizeUrl(registered, "short"))))
        {
        }

        async Task<(string Handle, string Verifier)> BeginAsync(string clientId)
        {
            var (verifier, challenge) = Pkce();
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, AuthorizeUrl(clientId, challenge)));
            var handle = HandleOf(response)!;
            secrets.Add(handle);
            secrets.Add(verifier);
            return (handle, verifier);
        }

        async Task<string> ApproveAsync(string handle)
        {
            using var response = await SendAsync(Consent(HttpMethod.Post, "/v1/agent_authorization/approve", admin, handle, project,
                Tagged(host, handle, new { name = "Claude Code", scopes = new[] { "database.read" } })));
            var code = QueryOf((await JsonOf(response)).GetProperty("redirect_to").GetString()!)["code"];
            secrets.Add(code);
            return code;
        }

        // Approve and exchange for the CIMD client; a wrong verifier, then the reuse.
        var (cimdHandle, cimdVerifier) = await BeginAsync(cimd);
        var cimdCode = await ApproveAsync(cimdHandle);
        using (var issued = await SendAsync(Exchange(cimd, cimdCode, cimdVerifier)))
        {
            secrets.Add((await JsonOf(issued)).GetProperty("access_token").GetString()!);
        }

        using (await SendAsync(Exchange(cimd, cimdCode, cimdVerifier)))
        {
        }

        var (handle, verifier) = await BeginAsync(registered);
        var code = await ApproveAsync(handle);
        using (await SendAsync(Exchange(registered, code, verifier[..^1] + "x")))
        {
        }

        using (await SendAsync(Exchange(registered, Pkce().Verifier, verifier)))
        {
        }

        var (denied, _) = await BeginAsync(cimd);
        using (await SendAsync(Consent(HttpMethod.Post, "/v1/agent_authorization/deny", admin, denied)))
        {
        }

        var logs = string.Join('\n', host.Logs.Entries.Select(e => $"{e.Message} {e.Exception}"));
        var stored = string.Join('\n', await ColumnAsync(owner, """
            SELECT payload::text FROM core.outbox_events
            UNION ALL SELECT payload::text FROM core.events
            UNION ALL SELECT coalesce(diff::text, '') || coalesce(actor_name, '') FROM core.audit_events
            UNION ALL SELECT payload::text FROM core.jobs
            UNION ALL SELECT coalesce(response_body::text, '') FROM core.idempotency_keys
            """, Cancel));
        var traces = string.Join('\n', traced);
        foreach (var form in secrets.SelectMany(FormsOf))
        {
            Assert.DoesNotContain(form, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(form, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(form, traces, StringComparison.Ordinal);
        }

        // Bodies: only the approve answer holds a code, and the token answer its token; no handle anywhere, nor in a URL.
        foreach (var h in new[] { cimdHandle, handle, denied })
        {
            Assert.DoesNotContain(h, bodies.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(h, locations.ToString(), StringComparison.Ordinal);
        }

        Assert.Equal(["sha256 sha256"], await ColumnAsync(owner,
            "SELECT DISTINCT CASE WHEN octet_length(handle_hash) = 32 THEN 'sha256' END || ' ' || (SELECT DISTINCT CASE WHEN octet_length(code_hash) = 32 THEN 'sha256' END FROM ai.oauth_codes) FROM ai.oauth_requests", Cancel));

        // The metrics.
        foreach (var expected in (string[])[
            "orvano.ai.oauth.registrations outcome=created", "orvano.ai.oauth.registrations outcome=invalid",
            "orvano.ai.oauth.metadata_fetches outcome=fetched", "orvano.ai.oauth.metadata_fetches outcome=cached",
            "orvano.ai.oauth.authorizations outcome=started", "orvano.ai.oauth.authorizations outcome=refused",
            "orvano.ai.oauth.authorizations outcome=approved", "orvano.ai.oauth.authorizations outcome=denied",
            "orvano.ai.oauth.tokens outcome=issued", "orvano.ai.oauth.tokens outcome=reused", "orvano.ai.oauth.tokens outcome=invalid_grant"])
        {
            Assert.Contains(expected, measured);
        }
    }

    private static HttpRequestMessage Exchange(string clientId, string code, string verifier) => new(HttpMethod.Post, "/oauth/token")
    {
        Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = RedirectUri,
        }),
    };

    private static async Task<System.Text.Json.JsonElement> JsonOf(HttpResponseMessage response) =>
        System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement.Clone();
}
