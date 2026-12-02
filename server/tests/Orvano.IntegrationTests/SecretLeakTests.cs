using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.SecretsTestHelpers;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// No secret leaks (spec 0009, AC-9, AC-10): with <c>Debug</c> logs, across the HTTP thread, a validation failure, each
/// crypto failure, the startup failures and a full rotation, no log, problem body or platform row holds the plaintext,
/// a master key or a data key. The idempotency request hash is an HMAC keyed from the master key.
/// </summary>
public sealed class SecretLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Plaintext = "Pl41ntext-SMTP-password-that-must-never-leak";

    private static readonly JsonSerializerOptions SnakeCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> DebugKeys(string current, string? previous = null)
    {
        var settings = Keys(current, previous);
        settings["Logging:LogLevel:Default"] = "Debug";
        return settings;
    }

    [Fact]
    public async Task Nothing_secret_reaches_a_log_a_body_or_a_platform_row()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var superuser = postgres.SuperuserFor(owner);
        var (a, b) = (OrvanoAppFactory.NewMasterKey(), OrvanoAppFactory.NewMasterKey());
        var project = ProjectId.New();
        var gone = ProjectId.New();
        var bodies = new List<string>();
        var logs = new StringBuilder();
        var dataKeys = new List<byte[]>();

        await using (var host = await Create(owner, DebugKeys(a)).StartAsync(Cancel))
        {
            using var client = host.CreateClient();
            var actor = NewAccount();
            async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
            {
                using (request)
                {
                    var response = await client.SendAsync(request, Cancel);
                    bodies.Add(await response.Content.ReadAsStringAsync(Cancel));
                    return response;
                }
            }

            // The thread: protect through HTTP, with an idempotency key so a request hash is stored.
            var body = JsonSerializer.Serialize(new { name = "smtp", value = Plaintext });
            var create = Request(HttpMethod.Post, $"/v1/test/projects/{project}/secrets", body, actor);
            create.Headers.Add("Idempotency-Key", "leak-create");
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(create)).StatusCode);
            using (var other = await SendAsync(Request(HttpMethod.Post, $"/v1/test/projects/{gone}/secrets", new { name = "smtp", value = Plaintext }, actor)))
            {
                Assert.Equal(HttpStatusCode.Created, other.StatusCode);
            }

            dataKeys.AddRange(await DataKeysAsync(host, superuser));

            // The request hash: HMAC-SHA256 under the key derived from the master key, not a plain SHA-256.
            var stored = await ScalarAsync<byte[]>(superuser, "SELECT request_hash FROM core.idempotency_keys WHERE key = 'leak-create'", Cancel);
            var message = Encoding.UTF8.GetBytes($"POST\n/v1/test/projects/{project}/secrets\n\n").Concat(Encoding.UTF8.GetBytes(body)).ToArray();
            var hashKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, Convert.FromBase64String(a), 32, [], "orvano/idempotency/request-hash/v1"u8.ToArray());
            Assert.Equal(HMACSHA256.HashData(hashKey, message), stored);
            Assert.NotEqual(SHA256.HashData(message), stored);

            // A validation failure, and the body error for an empty secret.
            using (var tooLong = await SendAsync(Request(HttpMethod.Post, $"/v1/test/projects/{project}/secrets", new { name = new string('n', 101), value = Plaintext }, actor)))
            {
                await ProblemAsync(tooLong, HttpStatusCode.BadRequest, "request.validation_failed");
            }

            using (var empty = await SendAsync(Request(HttpMethod.Post, $"/v1/test/projects/{project}/secrets", new { name = "smtp", value = "" }, actor)))
            {
                var problem = await ProblemAsync(empty, HttpStatusCode.BadRequest, "request.validation_failed");
                var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
                Assert.Equal("value", error.GetProperty("field").GetString());
                Assert.Equal("invalid_type", error.GetProperty("code").GetString());
                Assert.Equal("This field has the wrong type or may not be null.", error.GetProperty("detail").GetString());
            }

            // Each crypto failure escapes the open probe and answers 500 internal.error with no crypto detail.
            await host.InScopeAsync<bool>(async services =>
            {
                services.GetRequiredService<TenantContextHolder>().Set(actor);
                await using var connection = await services.GetRequiredService<Npgsql.NpgsqlDataSource>().OpenConnectionAsync(Cancel);
                await using var transaction = await connection.BeginTransactionAsync(Cancel);
                var deleted = await services.GetRequiredService<ISecretKeys>().DeleteProjectKeyAsync(connection, transaction, gone, DateTimeOffset.UtcNow, Cancel);
                await transaction.CommitAsync(Cancel);
                return deleted;
            });

            foreach (var (path, open) in new (ProjectId Project, SecretOpen Open)[]
                     {
                         (project, new SecretOpen(AsProject: ProjectId.New().ToString())),
                         (project, new SecretOpen(Instance: true)),
                         (project, new SecretOpen(Purpose: "test.other.value")),
                         (project, new SecretOpen(Context: "another")),
                         (project, new SecretOpen(FlipByte: 30)),
                         (project, new SecretOpen(Truncate: 40)),
                         (gone, new SecretOpen()),
                     })
            {
                using var response = await SendAsync(Request(HttpMethod.Post, $"/v1/test/projects/{path}/secrets/smtp/open", JsonSerializer.Serialize(open, SnakeCase), actor));
                var problem = await ProblemAsync(response, HttpStatusCode.InternalServerError, "internal.error");
                Assert.DoesNotContain("data key", problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("authentication", problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
            }

            logs.AppendLine(host.Logs.AllText);
        }

        // The startup failures: a key that is not base64, a previous key equal to the current one, a missing key.
        foreach (var settings in new[] { DebugKeys("not-base64-" + Plaintext), DebugKeys(a, previous: a) })
        {
            await using var failing = new OrvanoAppFactory(UnreachableDatabase, settings: settings);
            Assert.NotNull(failing.StartupValidationFailure());
            logs.AppendLine(failing.Logs.AllText);
        }

        await using (var wrongKey = Create(owner, DebugKeys(b)))
        {
            _ = wrongKey.Services;
            await wrongKey.WaitForStopAsync(Cancel);
            logs.AppendLine(wrongKey.Logs.AllText);
            Environment.ExitCode = 0;
        }

        // A full rotation from A to B.
        await using (var rotating = await PipelineTestHost.Create(owner, settings: new Dictionary<string, string>(DebugKeys(b, previous: a)) { ["Secrets:RewrapBatchSize"] = "1" }).StartAsync(Cancel))
        {
            await rotating.Jobs().RunJobsOnceAsync(Cancel);
            Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.data_keys WHERE master_key_id <> $1", Cancel, rotating.Services.GetRequiredService<MasterKeyring>().CurrentId));
            Assert.All(await DataKeysAsync(rotating, superuser), key => Assert.Contains(dataKeys, known => known.AsSpan().SequenceEqual(key)));
            logs.AppendLine(rotating.Logs.AllText);
        }

        var rows = string.Join(Environment.NewLine, [
            .. await ColumnAsync(superuser, "SELECT row_to_json(t)::text FROM core.audit_events t", Cancel),
            .. await ColumnAsync(superuser, "SELECT row_to_json(t)::text FROM core.jobs t", Cancel),
            .. await ColumnAsync(superuser, "SELECT row_to_json(t)::text || convert_from(coalesce(t.response_body, ''::bytea), 'UTF8') FROM core.idempotency_keys t", Cancel),
        ]);
        Assert.Contains("data_key.created", rows, StringComparison.Ordinal);
        Assert.Contains("leak-create", rows, StringComparison.Ordinal);
        Assert.Contains("data_key.rewrapped", rows, StringComparison.Ordinal);

        var haystacks = new Dictionary<string, string> { ["logs"] = logs.ToString(), ["bodies"] = string.Join(Environment.NewLine, bodies), ["rows"] = rows };
        var needles = new Dictionary<string, string> { ["the plaintext"] = Plaintext };
        foreach (var (name, key) in new[] { ("master key A", Convert.FromBase64String(a)), ("master key B", Convert.FromBase64String(b)) }.Concat(dataKeys.Select((k, i) => ($"data key {i}", k))))
        {
            needles[$"{name} as base64"] = Convert.ToBase64String(key);
            needles[$"{name} as hex"] = Convert.ToHexString(key);
        }

        Assert.Equal(2, dataKeys.Count);
        Assert.Contains("The secret probe got SecretCreate { Name = smtp, Value = [redacted] }", logs.ToString(), StringComparison.Ordinal);
        foreach (var (place, text) in haystacks)
        {
            foreach (var (what, needle) in needles)
            {
                Assert.False(text.Contains(needle, StringComparison.OrdinalIgnoreCase), $"The {place} hold {what}.");
            }
        }
    }

    [Fact]
    public async Task The_contract_marks_a_secret_as_a_write_only_password_string()
    {
        await using var host = Create(UnreachableDatabase);

        var document = (await host.Services.GetRequiredService<ContractBuilder>().BuildAsync(Cancel)).OpenApi;
        var schema = Resolve(document, document["components"]!["schemas"]!["SecretCreate"]!["properties"]!["value"]!);

        Assert.Equal("string", schema["type"]!.GetValue<string>());
        Assert.Equal("password", schema["format"]!.GetValue<string>());
        Assert.True(schema["writeOnly"]!.GetValue<bool>());
    }

    private static JsonNode Resolve(JsonObject document, JsonNode schema) =>
        schema["$ref"]?.GetValue<string>() is { } reference
            ? document["components"]!["schemas"]![reference.Split('/')[^1]]!
            : schema;

    // Every data key in the table, unwrapped with the host's keyring: what the search must never find.
    private static async Task<List<byte[]>> DataKeysAsync(OrvanoAppFactory host, string superuser)
    {
        var ring = host.Services.GetRequiredService<MasterKeyring>();
        var keys = new List<byte[]>();
        foreach (var row in await ColumnAsync(superuser, "SELECT id || ',' || coalesce(project_id::text, '') || ',' || encode(wrapped_key, 'base64') || ',' || master_key_id FROM core.data_keys", Cancel))
        {
            var parts = row.Split(',');
            var scope = SecretScope.FromProjectColumn(parts[1].Length == 0 ? null : Guid.Parse(parts[1]));
            keys.Add(ring.Unwrap(parts[3], Guid.Parse(parts[0]), scope, Convert.FromBase64String(parts[2].Replace("\n", "", StringComparison.Ordinal))));
        }

        return keys;
    }

    [Fact]
    public async Task No_password_setup_token_or_session_token_reaches_a_log_a_body_or_a_platform_row()
    {
        // Spec 0010, AC-5 and AC-9: a claim, a sign in, a failed sign in, a password change and a reset, with Debug logs.
        const string Changed = "Ch4nged-console-password-never-logged";
        const string Reset = "R3set-console-password-never-logged";
        var owner = await postgres.CreateDatabaseAsync();
        var superuser = postgres.SuperuserFor(owner);
        var bodies = new StringBuilder();
        var tokens = new List<string>();
        var settings = AuthTestSupport.Settings(new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug", ["Logging:LogLevel:Npgsql"] = "Debug" });

        await using var host = await Create(owner, settings).StartAsync(Cancel);
        await host.WaitForSetupAsync();
        using var client = AuthTestSupport.Client(host);

        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            using (request)
            {
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var response = await client.SendAsync(request, Cancel);
                bodies.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
                if (AuthTestSupport.SetCookie(response) is { } cookie && AuthTestSupport.CookieValue(cookie) is { Length: > 0 } value)
                {
                    tokens.Add(value);
                }

                return response;
            }
        }

        using var claim = await SendAsync(AuthTestSupport.Request(HttpMethod.Post, "/v1/setup/claim", null, AuthTestSupport.ClaimBody()));
        var session = await AuthTestSupport.SessionFromAsync(claim, HttpStatusCode.Created, Cancel);
        (await SendAsync(AuthTestSupport.Request(HttpMethod.Post, "/v1/account/sessions", null, new { email = AuthTestSupport.Email, password = AuthTestSupport.Password }))).Dispose();
        (await SendAsync(AuthTestSupport.Request(HttpMethod.Post, "/v1/account/sessions", null, new { email = AuthTestSupport.Email, password = Changed }))).Dispose();
        (await SendAsync(AuthTestSupport.Request(HttpMethod.Patch, "/v1/account", session, new { current_password = AuthTestSupport.Password, new_password = Changed }))).Dispose();
        var reset = await AuthTestSupport.RunAccountCommandAsync(owner, ["account", "reset-password", "--email", AuthTestSupport.Email, "--password-stdin"], Reset);
        Assert.Equal(0, reset.Code);

        string[] secrets = [AuthTestSupport.Password, Changed, Reset, AuthTestSupport.SetupToken, Orvano.Modules.Auth.Setup.SetupTokenFormat.Normalize(AuthTestSupport.SetupToken), .. tokens];
        Assert.True(tokens.Count >= 3, "The claim, the sign in and the password change each set a cookie.");
        var rows = string.Join("\n", await ColumnAsync(superuser, """
            SELECT coalesce(payload::text, '') FROM core.outbox_events
            UNION ALL SELECT coalesce(payload::text, '') FROM core.events
            UNION ALL SELECT concat_ws(' ', actor_name, target_id, diff::text) FROM core.audit_events
            UNION ALL SELECT concat_ws(' ', key, response_headers::text, convert_from(coalesce(response_body, ''::bytea), 'UTF8')) FROM core.idempotency_keys
            """, Cancel));
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, host.Logs.AllText, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, rows, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, reset.Output + reset.Error, StringComparison.Ordinal);
        }

        foreach (var secret in secrets.Where(s => !tokens.Contains(s)))
        {
            Assert.DoesNotContain(secret, bodies.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task No_invite_token_reaches_a_log_an_event_an_audit_row_the_idempotency_store_or_another_response()
    {
        // Spec 0011, AC-14: create, replace, preview, accept and revoke, with Debug logs. Only the create answers hold a token.
        var owner = await postgres.CreateDatabaseAsync();
        var superuser = postgres.SuperuserFor(owner);
        var otherBodies = new StringBuilder();
        var settings = AuthTestSupport.Settings(new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug", ["Logging:LogLevel:Npgsql"] = "Debug" });

        await using var host = await PipelineTestHost.Create(owner, settings: settings, consumers: false).StartAsync(Cancel);
        var admin = await host.ClaimAsAdminAsync(Cancel);
        using var client = AuthTestSupport.Client(host);

        async Task<string> SendAsync(HttpRequestMessage request, bool holdsToken = false)
        {
            using (request)
            {
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                using var response = await client.SendAsync(request, Cancel);
                var text = await response.Content.ReadAsStringAsync(Cancel);
                if (!holdsToken)
                {
                    otherBodies.AppendLine(text);
                }

                return text;
            }
        }

        string TokenOf(string body) => JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!;

        var first = TokenOf(await SendAsync(AuthTestSupport.Request(HttpMethod.Post, "/v1/invitations", admin, new { email = "grace@orvano.example.com", role = "viewer" }), holdsToken: true));
        var replacing = await SendAsync(AuthTestSupport.Request(HttpMethod.Post, "/v1/invitations", admin, new { email = "grace@orvano.example.com", role = "developer" }), holdsToken: true);
        var second = TokenOf(replacing);
        var revokedBody = await SendAsync(AuthTestSupport.Request(HttpMethod.Post, "/v1/invitations", admin, new { email = "linus@orvano.example.com", role = "viewer" }), holdsToken: true);
        var revoked = TokenOf(revokedBody);
        var revokedId = JsonDocument.Parse(revokedBody).RootElement.GetProperty("id").GetString();

        await SendAsync(AuthTestSupport.Preview(first));
        await SendAsync(AuthTestSupport.Preview(second));
        await SendAsync(AuthTestSupport.Request(HttpMethod.Delete, $"/v1/invitations/{revokedId}", admin));
        await SendAsync(AuthTestSupport.Preview(revoked));
        await SendAsync(AuthTestSupport.Accept(first));
        await SendAsync(AuthTestSupport.Accept(second));
        await SendAsync(AuthTestSupport.Request(HttpMethod.Get, "/v1/invitations", admin));
        await host.RunMemberPipelineAsync(Cancel);

        var rows = string.Join("\n", await ColumnAsync(superuser, """
            SELECT coalesce(payload::text, '') FROM core.outbox_events
            UNION ALL SELECT coalesce(payload::text, '') FROM core.events
            UNION ALL SELECT concat_ws(' ', actor_name, target_id, diff::text) FROM core.audit_events
            UNION ALL SELECT concat_ws(' ', key, response_headers::text, convert_from(coalesce(response_body, ''::bytea), 'UTF8')) FROM core.idempotency_keys
            UNION ALL SELECT coalesce(payload::text, '') FROM core.jobs
            """, Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.audit_events WHERE action = 'invitation.accepted'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.audit_events WHERE action = 'invitation.revoked'", Cancel));
        foreach (var token in new[] { first, second, revoked })
        {
            Assert.DoesNotContain(token, host.Logs.AllText, StringComparison.Ordinal);
            Assert.DoesNotContain(token, rows, StringComparison.Ordinal);
            Assert.DoesNotContain(token, otherBodies.ToString(), StringComparison.Ordinal);
        }
    }
}
