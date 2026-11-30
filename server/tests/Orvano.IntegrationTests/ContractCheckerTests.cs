using System.Net;
using System.Text.Json.Nodes;
using Orvano.Infrastructure.Api.Contract;
using static Orvano.IntegrationTests.ApiTestHost;

namespace Orvano.IntegrationTests;

/// <summary>The response check: each rule against a small fixed document, then live calls (spec 0007, AC-13).</summary>
public sealed class ContractCheckerTests
{
    private const string RequestId = "req_01jf0000000000000000000000";

    private static readonly JsonObject Document = ContractChecker.Strict(JsonNode.Parse("""
        {
          "paths": {
            "/v1/things": {
              "post": {
                "operationId": "things.create",
                "x-orvano-errors": ["things.taken"],
                "requestBody": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/ThingCreate" } } } },
                "responses": {
                  "201": {
                    "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Thing" } } },
                    "headers": { "Orvano-Request-Id": { "$ref": "#/components/headers/Orvano-Request-Id" }, "Location": { "$ref": "#/components/headers/Location" } }
                  },
                  "409": { "content": { "application/problem+json": { "schema": { "$ref": "#/components/schemas/Problem" } } } },
                  "default": { "$ref": "#/components/responses/Problem" }
                }
              }
            },
            "/v1/things/{thing_id}": {
              "delete": { "operationId": "things.delete", "responses": { "204": { "description": "No Content" }, "default": { "$ref": "#/components/responses/Problem" } } }
            }
          },
          "components": {
            "schemas": {
              "Thing": { "required": ["id", "name"], "type": "object", "properties": { "id": { "type": "string", "pattern": "^thg_[a-z]+$" }, "name": { "type": "string" } } },
              "ThingCreate": { "required": ["name"], "type": "object", "properties": { "name": { "type": "string", "maxLength": 5 } } },
              "Problem": { "required": ["code", "status", "request_id"], "type": "object", "properties": { "code": { "type": "string" }, "status": { "type": "integer" }, "request_id": { "type": "string" } } },
              "DryRunResult": { "required": ["dry_run", "status", "result"], "type": "object", "properties": { "dry_run": { "type": "boolean" }, "status": { "type": "integer" }, "result": {} } }
            },
            "headers": {
              "Orvano-Request-Id": { "required": true, "schema": { "type": "string" } },
              "Location": { "required": true, "schema": { "type": "string" } }
            },
            "responses": {
              "Problem": {
                "headers": { "Orvano-Request-Id": { "$ref": "#/components/headers/Orvano-Request-Id" } },
                "content": { "application/problem+json": { "schema": { "$ref": "#/components/schemas/Problem" } } }
              }
            }
          }
        }
        """)!.AsObject());

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void A_good_exchange_passes()
    {
        Assert.Null(ContractChecker.Check(Document, Created("""{"id":"thg_a","name":"one"}""")));
        Assert.Null(ContractChecker.Check(Document, Exchange("GET", "/healthz", 200, "text/plain", "ok")));
        Assert.Null(ContractChecker.Check(Document, Exchange("GET", "/v1/unknown", 404, "application/problem+json", Problem("route.not_found", 404))));
    }

    [Fact]
    public void Rule_1_a_problem_body_matches_Problem() =>
        AssertRule(1, "/status", Exchange("GET", "/v1/unknown", 404, "application/problem+json", $$"""{"code":"route.not_found","status":"404","request_id":"{{RequestId}}"}"""));

    [Fact]
    public void Rule_2_an_undeclared_error_code_fails()
    {
        AssertRule(2, "/code", Exchange("POST", "/v1/things", 400, "application/problem+json", Problem("other.code", 400)), "undeclared error code 'other.code'");
        Assert.Null(ContractChecker.Check(Document, Exchange("POST", "/v1/things", 409, "application/problem+json", Problem("things.taken", 409))));
        Assert.Null(ContractChecker.Check(Document, Exchange("POST", "/v1/things", 400, "application/problem+json", Problem("request.invalid", 400))));
    }

    [Fact]
    public void Rule_3_an_undeclared_status_fails() =>
        AssertRule(3, "", Exchange("POST", "/v1/things", 200, "application/json", """{"id":"thg_a","name":"one"}"""), "status 200 is not declared");

    [Fact]
    public void Rule_4_the_body_matches_its_type()
    {
        AssertRule(4, "/extra", Created("""{"id":"thg_a","name":"one","extra":1}"""), "a field the contract does not name");
        AssertRule(4, "/id", Created("""{"id":"nope","name":"one"}"""));
        AssertRule(4, "/name", Created("""{"id":"thg_a"}"""));
        AssertRule(4, "", Created("""{"id":"thg_a","name":"one"}""", contentType: "application/vnd.other+json"));
    }

    [Fact]
    public void Rule_5_a_204_has_no_body() =>
        AssertRule(5, "", Exchange("DELETE", "/v1/things/thg_a", 204, "application/json", "{}"));

    [Fact]
    public void Rule_6_a_required_header_is_present() =>
        AssertRule(6, "", Created("""{"id":"thg_a","name":"one"}""", location: false), "Location");

    [Fact]
    public void Rule_7_a_request_body_matches_on_success()
    {
        AssertRule(7, "/name", Created("""{"id":"thg_a","name":"one"}""", request: """{"name":"too long"}"""));
        Assert.Null(ContractChecker.Check(Document, Exchange("POST", "/v1/things", 400, "application/problem+json", Problem("request.invalid", 400)) with { RequestBody = """{"wrong":1}""", RequestContentType = "application/json" }));
    }

    [Fact]
    public void Rule_8_a_dry_run_answers_the_envelope_of_a_declared_success()
    {
        var dryRun = new Dictionary<string, string> { ["Orvano-Dry-Run"] = "true", ["Orvano-Request-Id"] = RequestId };
        ContractExchange DryRun(string body) => Exchange("POST", "/v1/things", 200, "application/json", body) with
        {
            RequestHeaders = new Dictionary<string, string> { ["Orvano-Dry-Run"] = "true" },
            ResponseHeaders = dryRun,
        };

        Assert.Null(ContractChecker.Check(Document, DryRun("""{"dry_run":true,"status":201,"result":{"id":"thg_a","name":"one"}}""")));
        AssertRule(8, "/result/extra", DryRun("""{"dry_run":true,"status":201,"result":{"id":"thg_a","name":"one","extra":1}}"""));
        AssertRule(8, "/status", DryRun("""{"dry_run":true,"status":202,"result":null}"""));
        AssertRule(8, "/dry_run", DryRun("""{"dry_run":"yes","status":201,"result":null}"""));
    }

    // ---- live calls through the checking client ----------------------------------------------------------------

    [Fact]
    public async Task The_liar_probes_fail_a_live_call()
    {
        await using var host = Create(UnreachableDatabase);
        using var client = host.CreateClient();

        var extra = await Assert.ThrowsAsync<ContractViolationException>(() => client.GetAsync("/v1/test/liars/extra_field", Cancel));
        Assert.Equal(4, extra.Violation!.Rule);
        Assert.Equal("/surprise", extra.Violation.Place);
        Assert.Contains("test_liars.extra_field", extra.Message, StringComparison.Ordinal);
        Assert.Contains(ContractDocument.ExportCommand, extra.Message, StringComparison.Ordinal);

        var undeclared = await Assert.ThrowsAsync<ContractViolationException>(() => client.GetAsync("/v1/test/liars/undeclared_code", Cancel));
        Assert.Equal(2, undeclared.Violation!.Rule);
        Assert.Contains("undeclared error code 'probe.liar_code'", undeclared.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dry_runs_of_a_create_and_a_delete_pass()
    {
        await using var host = Create(UnreachableDatabase);
        using var client = host.CreateClient();

        using var create = Request(HttpMethod.Post, "/v1/test/widgets", new { name = "dry", color = (string?)null, size = (int?)null });
        create.Headers.Add("Orvano-Dry-Run", "true");
        using var created = await client.SendAsync(create, Cancel);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        using var delete = Request(HttpMethod.Delete, $"/v1/test/widgets/{Guid.CreateVersion7()}");
        delete.Headers.Add("Orvano-Dry-Run", "true");
        using var deleted = await client.SendAsync(delete, Cancel);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
    }

    [Fact]
    public async Task A_call_with_rate_limits_off_passes()
    {
        await using var host = Create(UnreachableDatabase, settings: new Dictionary<string, string> { ["Api:RateLimits:Enabled"] = "false" });
        using var client = host.CreateClient();

        using var response = await client.GetAsync("/v1/test/json", Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("RateLimit-Limit"));
    }

    [Fact]
    public async Task A_skipped_request_is_not_checked()
    {
        await using var host = Create(UnreachableDatabase);
        using var client = host.CreateClient();

        // The liar on purpose: Skip lets a test look at a raw exchange.
        using var response = await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, "/v1/test/liars/extra_field")), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static void AssertRule(int rule, string place, ContractExchange exchange, string? text = null)
    {
        var violation = ContractChecker.Check(Document, exchange);
        Assert.NotNull(violation);
        Assert.True(rule == violation.Rule, violation.Message);
        Assert.Equal(place, violation.Place);
        if (text is not null)
        {
            Assert.Contains(text, violation.Message, StringComparison.Ordinal);
        }
    }

    private static ContractExchange Created(string body, bool location = true, string contentType = "application/json", string? request = null)
    {
        var headers = new Dictionary<string, string> { ["Orvano-Request-Id"] = RequestId };
        if (location)
        {
            headers["Location"] = "/v1/things/thg_a";
        }

        return Exchange("POST", "/v1/things", 201, contentType, body) with
        {
            ResponseHeaders = headers,
            RequestBody = request ?? """{"name":"one"}""",
            RequestContentType = "application/json",
        };
    }

    private static ContractExchange Exchange(string method, string path, int status, string contentType, string body) =>
        new(method, path, new Dictionary<string, string>(), null, null, status,
            new Dictionary<string, string> { ["Orvano-Request-Id"] = RequestId }, contentType, body);

    private static string Problem(string code, int status) => $$"""{"code":"{{code}}","status":{{status}},"request_id":"{{RequestId}}"}""";
}
