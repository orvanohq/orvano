using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using static Orvano.IntegrationTests.ApiTestHost;

namespace Orvano.IntegrationTests;

/// <summary>
/// The parts of the shared pipeline (spec 0006) that never reach Postgres: the problem shape, the request ID and
/// client IP, security headers, the JSON rules, body failures, validation, and create, update and delete. The host
/// runs against an address nothing listens on.
/// </summary>
public sealed class ApiPipelineTests : IAsyncDisposable
{
    private static readonly string[] ProblemFields = ["code", "detail", "docs_url", "hint", "request_id", "status", "title", "type"];

    private readonly OrvanoAppFactory _factory = Create(UnreachableDatabase);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // ---- AC-1: the problem shape ---------------------------------------------------------------------------

    [Fact]
    public async Task An_unknown_path_answers_route_not_found_with_exactly_the_eight_fields()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/nothing/here", Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.NotFound, "route.not_found");
        Assert.Equal(ProblemFields, body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("https://orvano.dev/errors/route.not_found", body.GetProperty("type").GetString());
        Assert.Equal("Route not found", body.GetProperty("title").GetString());
        Assert.Equal(404, body.GetProperty("status").GetInt32());
        Assert.Equal("No route matches GET /v1/nothing/here.", body.GetProperty("detail").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("hint").GetString()));
        Assert.Equal("https://orvano.dev/docs/api/errors/#route.not_found", body.GetProperty("docs_url").GetString());
        Assert.StartsWith("req_", body.GetProperty("request_id").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_path_outside_v1_also_answers_a_problem()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/nope", Cancel);

        await ProblemAsync(response, HttpStatusCode.NotFound, "route.not_found");
    }

    [Fact]
    public async Task A_wrong_method_answers_route_method_not_allowed_with_an_allow_header()
    {
        using var client = _factory.CreateClient();
        using var response = await client.PutAsync("/v1/test/authors", new StringContent("{}", Encoding.UTF8, "application/json"), Cancel);

        await ProblemAsync(response, HttpStatusCode.MethodNotAllowed, "route.method_not_allowed");
        Assert.Contains("POST", response.Content.Headers.Allow);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task An_unhandled_exception_answers_internal_error_with_no_exception_text(string method)
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/v1/test/throw"), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.InternalServerError, "internal.error");
        Assert.Equal("Something went wrong on the server.", body.GetProperty("detail").GetString());
        Assert.Equal("Retry the request. If it keeps failing, give the request_id to whoever runs this server.", body.GetProperty("hint").GetString());
        var text = body.GetRawText();
        Assert.DoesNotContain("SECRET_TEXT", text, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", text, StringComparison.Ordinal);
        Assert.DoesNotContain(" at ", text, StringComparison.Ordinal);
    }

    // ---- AC-2: only registered codes ------------------------------------------------------------------------

    [Fact]
    public async Task A_problem_with_an_unregistered_code_answers_internal_error()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/test/unregistered", Cancel);

        await ProblemAsync(response, HttpStatusCode.InternalServerError, "internal.error");
        Assert.Contains(_factory.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("test.unregistered", StringComparison.Ordinal));
    }

    // ---- AC-3: the request ID --------------------------------------------------------------------------------

    [Fact]
    public async Task Every_response_carries_a_fresh_request_id_and_a_sent_one_is_ignored()
    {
        using var client = _factory.CreateClient();
        var sent = "req_01jf0000000000000000000000";
        using var request = new HttpRequestMessage(HttpMethod.Get, "/healthz");
        request.Headers.Add("Orvano-Request-Id", sent);
        request.Headers.Add("X-Request-Id", sent);

        using var first = await client.SendAsync(request, Cancel);
        using var second = await client.GetAsync("/healthz", Cancel);

        var one = first.Headers.GetValues("Orvano-Request-Id").Single();
        var two = second.Headers.GetValues("Orvano-Request-Id").Single();
        Assert.StartsWith("req_", one, StringComparison.Ordinal);
        Assert.NotEqual(sent, one);
        Assert.NotEqual(one, two);
    }

    [Fact]
    public async Task A_log_line_written_in_a_handler_carries_the_responses_request_id()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/test/log", Cancel);

        var id = response.Headers.GetValues("Orvano-Request-Id").Single();
        var line = Assert.Single(_factory.Logs.Entries, e => e.Message == "The probe handler ran");
        Assert.Equal(id, line.Scope?["request_id"]);
    }

    // ---- AC-4: the client IP ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("10.0.0.5", "203.0.113.9", "203.0.113.9")]
    [InlineData("198.51.100.7", "203.0.113.9", "198.51.100.7")]
    [InlineData("10.0.0.5", "203.0.113.9, 192.168.1.2", "192.168.1.2")]
    [InlineData("::ffff:10.0.0.5", "203.0.113.9", "203.0.113.9")]
    public async Task The_client_ip_trusts_forwarded_for_only_from_a_trusted_peer(string peer, string forwardedFor, string expected)
    {
        using var client = _factory.CreateClient();
        using var request = Request(HttpMethod.Get, "/v1/test/ip", peer: peer);
        request.Headers.Add("X-Forwarded-For", forwardedFor);

        using var response = await client.SendAsync(request, Cancel);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(expected, json.RootElement.GetProperty("ip").GetString());
    }

    // ---- AC-19: security headers ------------------------------------------------------------------------------

    [Fact]
    public async Task A_v1_response_has_the_five_security_headers_and_no_server_header()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/test/json", Cancel);

        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        Assert.Equal("DENY", Header(response, "X-Frame-Options"));
        Assert.Equal("no-referrer", Header(response, "Referrer-Policy"));
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", Header(response, "Content-Security-Policy"));
        Assert.Equal("no-store", Header(response, "Cache-Control"));
        Assert.Null(Header(response, "Server"));
        Assert.Null(Header(response, "Strict-Transport-Security"));
    }

    [Fact]
    public async Task Security_headers_are_on_problems_too_and_an_endpoints_own_header_wins()
    {
        using var client = _factory.CreateClient();
        using var problem = await client.GetAsync("/v1/test/throw", Cancel);
        using var cached = await client.GetAsync("/v1/test/cache", Cancel);

        // The framework's exception handler sets its own no-cache, no-store; it stays, and still holds no-store.
        Assert.Contains("no-store", Header(problem, "Cache-Control"), StringComparison.Ordinal);
        Assert.Equal("nosniff", Header(problem, "X-Content-Type-Options"));
        Assert.Equal("max-age=60", Header(cached, "Cache-Control"));
    }

    [Theory]
    [InlineData("api.example.com", true)]
    [InlineData("localhost", false)]
    public async Task Hsts_is_sent_over_https_from_a_trusted_proxy_on_a_real_host_name_only(string host, bool expected)
    {
        using var client = _factory.CreateClient();
        using var request = Request(HttpMethod.Get, "/v1/test/json", peer: "10.0.0.5");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Host = host;

        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal(expected ? "max-age=31536000" : null, Header(response, "Strict-Transport-Security"));
    }

    // ---- AC-5: JSON output ------------------------------------------------------------------------------------

    [Fact]
    public async Task Json_responses_use_snake_case_write_nulls_enums_ids_and_utc_microsecond_timestamps()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/test/json", Cancel);

        var project = Orvano.Wire.Ids.ProjectId.From(Guid.Parse("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"));
        Assert.Equal(
            $$"""{"note":null,"color":"dark_blue","kind":"api_key","project":"{{project}}","at":"2026-11-29T15:04:05.123456Z"}""",
            await response.Content.ReadAsStringAsync(Cancel));
    }

    // ---- AC-6: body failures ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_body_that_is_not_json_answers_415()
    {
        using var client = _factory.CreateClient();
        using var response = await client.PostAsync("/v1/test/authors", new StringContent("author_id=1", Encoding.UTF8, "text/plain"), Cancel);

        await ProblemAsync(response, HttpStatusCode.UnsupportedMediaType, "request.unsupported_media_type");
    }

    [Fact]
    public async Task A_body_over_the_limit_answers_413_also_when_chunked()
    {
        using var client = _factory.CreateClient();
        var big = "{\"title\":\"" + new string('a', 1_048_577) + "\"}";
        using var sized = await client.PostAsync("/v1/test/authors", new StringContent(big, Encoding.UTF8, "application/json"), Cancel);

        using var chunked = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(big)));
        chunked.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/test/authors") { Content = chunked };
        request.Headers.TransferEncodingChunked = true;
        using var streamed = await client.SendAsync(request, Cancel);

        await ProblemAsync(sized, HttpStatusCode.RequestEntityTooLarge, "request.too_large");
        await ProblemAsync(streamed, HttpStatusCode.RequestEntityTooLarge, "request.too_large");
    }

    [Fact]
    public async Task Broken_json_answers_request_invalid_with_line_and_position()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/authors", "{\n  \"author_id\": SECRETVALUE"), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.invalid");
        Assert.Equal("The body is not valid JSON (line 2, position 16).", body.GetProperty("detail").GetString());
        Assert.DoesNotContain("SECRETVALUE", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_body_answers_request_invalid()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/authors", ""), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.invalid");
        Assert.Equal("A JSON body is required.", body.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task An_unknown_field_answers_request_unknown_field_with_the_closest_name()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/authors",
            """{"autor_id":"SECRETVALUE","author_id":"a","title":"t","count":1}"""), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.unknown_field");
        Assert.Equal("Did you mean 'author_id'?", body.GetProperty("hint").GetString());
        var error = Assert.Single(body.GetProperty("errors").EnumerateArray());
        Assert.Equal("body", error.GetProperty("in").GetString());
        Assert.Equal("autor_id", error.GetProperty("field").GetString());
        Assert.Equal("unknown_field", error.GetProperty("code").GetString());
        Assert.DoesNotContain("SECRETVALUE", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_unknown_fields_are_both_listed_and_the_hint_lists_the_allowed_fields()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/authors",
            """{"zzzzzz":1,"author_id":"a","qqqqqq":2,"title":"t","count":1}"""), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.unknown_field");
        Assert.Equal(["zzzzzz", "qqqqqq"], body.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()));
        Assert.Equal("Allowed fields: author_id, count, title.", body.GetProperty("hint").GetString());
    }

    [Fact]
    public async Task A_field_of_the_wrong_type_answers_invalid_type()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/authors",
            """{"author_id":"a","title":"t","count":"SECRETVALUE"}"""), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(body.GetProperty("errors").EnumerateArray());
        Assert.Equal("count", error.GetProperty("field").GetString());
        Assert.Equal("invalid_type", error.GetProperty("code").GetString());
        Assert.DoesNotContain("SECRETVALUE", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Null_where_it_is_not_allowed_answers_invalid_type()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/authors",
            """{"author_id":null,"title":"t","count":1}"""), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(body.GetProperty("errors").EnumerateArray());
        Assert.Equal("author_id", error.GetProperty("field").GetString());
        Assert.Equal("invalid_type", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Missing_required_fields_each_get_a_required_entry()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/authors", """{"title":"t"}"""), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.validation_failed");
        var errors = body.GetProperty("errors").EnumerateArray().ToList();
        Assert.Equal(["author_id", "count"], errors.Select(e => e.GetProperty("field").GetString()).Order(StringComparer.Ordinal));
        Assert.All(errors, e => Assert.Equal("required", e.GetProperty("code").GetString()));
    }

    // ---- AC-7: validation -------------------------------------------------------------------------------------

    [Fact]
    public async Task Every_broken_rule_is_listed_at_once_and_the_handler_does_not_run()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/orders", """
            {"name":"far too long a name","quantity":9,"address":{"city":null,"zip":"1234567"},
             "items":[{"email":"a@example.com"},{"email":"not an email"}],"nickname":"waytoolong"}
            """), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.validation_failed");
        var errors = body.GetProperty("errors").EnumerateArray()
            .Select(e => (In: e.GetProperty("in").GetString(), Field: e.GetProperty("field").GetString(), Code: e.GetProperty("code").GetString()))
            .OrderBy(e => e.Field, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(
            [("body", "address.city", "required"), ("body", "address.zip", "too_long"), ("body", "items[1].email", "invalid_format"),
             ("body", "name", "too_long"), ("body", "nickname", "too_long"), ("body", "quantity", "out_of_range")],
            errors);
        Assert.Equal("6 fields failed validation.", body.GetProperty("detail").GetString());
        Assert.Equal(0, _factory.Services.GetService(typeof(ProbeCounters)) is ProbeCounters counters ? counters["orders"] : -1);
    }

    [Fact]
    public async Task An_optional_field_left_out_is_not_checked()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/orders",
            """{"name":"ok","quantity":1,"address":{"city":"Lagos"}}"""), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_query_parameter_rule_reports_in_query_with_its_wire_name()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/test/search?term=toolong", Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(body.GetProperty("errors").EnumerateArray());
        Assert.Equal("query", error.GetProperty("in").GetString());
        Assert.Equal("term", error.GetProperty("field").GetString());
        Assert.Equal("too_long", error.GetProperty("code").GetString());
        Assert.Equal("Must be at most 3 characters.", error.GetProperty("detail").GetString());
    }

    // ---- AC-9: create, update, delete -------------------------------------------------------------------------

    [Fact]
    public async Task Create_answers_201_with_location_patch_merges_and_delete_answers_204()
    {
        using var client = _factory.CreateClient();
        using var created = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/widgets", """{"name":"Gear","color":"red","size":1}"""), Cancel);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var widget = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Cancel));
        var id = widget.RootElement.GetProperty("id").GetString();
        Assert.Equal($"/v1/test/widgets/{id}", created.Headers.Location?.OriginalString);

        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/v1/test/widgets/{id}")
        {
            Content = new StringContent("""{"color":null,"size":3}""", Encoding.UTF8, "application/merge-patch+json"),
        };
        using var patched = await client.SendAsync(patch, Cancel);
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        Assert.Equal($$"""{"id":"{{id}}","name":"Gear","color":null,"size":3}""", await patched.Content.ReadAsStringAsync(Cancel));

        using var deleted = await client.DeleteAsync($"/v1/test/widgets/{id}", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(await deleted.Content.ReadAsByteArrayAsync(Cancel));
    }

    [Fact]
    public async Task A_patch_that_sends_null_for_a_field_that_cannot_be_cleared_is_refused()
    {
        using var client = _factory.CreateClient();
        using var created = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/widgets", """{"name":"Gear","color":null,"size":null}"""), Cancel);
        using var widget = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Cancel));
        var id = widget.RootElement.GetProperty("id").GetString();

        using var response = await client.SendAsync(Request(HttpMethod.Patch, $"/v1/test/widgets/{id}", """{"name":null}"""), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("name", Assert.Single(body.GetProperty("errors").EnumerateArray()).GetProperty("field").GetString());
    }

    // Spec 0022, AC-2: an Optional<T> field of the wrong type names its field, as a plain property does, and never
    // echoes the value (found by /check verify: the inner read used to stamp its own root path, leaving the field empty).
    [Theory]
    [InlineData("""{"size":"SECRETVALUE"}""", "size")]
    [InlineData("""{"name":5}""", "name")]
    [InlineData("""{"color":true,"size":1}""", "color")]
    public async Task A_patch_field_of_the_wrong_type_names_the_field(string json, string field)
    {
        using var client = _factory.CreateClient();
        using var created = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/widgets", """{"name":"Gear","color":null,"size":null}"""), Cancel);
        using var widget = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Cancel));
        var id = widget.RootElement.GetProperty("id").GetString();

        using var response = await client.SendAsync(Request(HttpMethod.Patch, $"/v1/test/widgets/{id}", json), Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(body.GetProperty("errors").EnumerateArray());
        Assert.Equal(field, error.GetProperty("field").GetString());
        Assert.Equal("invalid_type", error.GetProperty("code").GetString());
        Assert.DoesNotContain("SECRETVALUE", body.GetRawText(), StringComparison.Ordinal);
    }

    // ---- service.unavailable -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_key_that_cannot_be_checked_because_the_database_is_down_answers_503_and_the_handler_does_not_run()
    {
        using var client = _factory.CreateClient();
        using var request = Request(HttpMethod.Post, "/v1/test/secret", actor: NewAccount());
        request.Headers.Add("Idempotency-Key", "key-down");

        using var response = await client.SendAsync(request, Cancel);

        await ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service.unavailable");
        Assert.Equal("5", response.Headers.GetValues("Retry-After").Single());
        Assert.Equal(0, _factory.Services.GetService(typeof(ProbeCounters)) is ProbeCounters counters ? counters["secret"] : -1);
    }

    // Spec 0045, AC-1: every answer of a tus operation carries the protocol version, one that started as an exception too.
    [Fact]
    public async Task A_tus_operation_that_throws_still_answers_with_the_protocol_version()
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/storage/photos/uploads");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer ork_" + new string('2', 48));
        request.Headers.TryAddWithoutValidation("Tus-Resumable", "1.0.0");

        using var response = await client.SendAsync(request, Cancel);

        await ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service.unavailable");
        Assert.Equal("1.0.0", Header(response, "Tus-Resumable"));
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? string.Join(", ", values)
            : null;
}
