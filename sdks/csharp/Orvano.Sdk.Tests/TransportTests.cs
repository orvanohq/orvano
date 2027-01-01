using System.Text.Json.Nodes;
using Orvano.Sdk.Tests.Fixture;
using Orvano.Sdk.Tests.Support;

namespace Orvano.Sdk.Tests;

/// <summary>Spec 0073, AC-6 to AC-8: headers, retries, errors and cancellation through the real transport.</summary>
public sealed class TransportTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_get_sends_the_credential_the_project_and_the_agent_and_no_key()
    {
        var handler = new FakeHandler().Json(200, Samples.Widget);
        var widget = await Fakes.Fixture(handler).Widget.GetAsync("wdg 1/x", Token);

        Assert.Equal("wdg_1", widget.Id);
        var seen = Assert.Single(handler.Seen);
        Assert.Equal(HttpMethod.Get, seen.Method);
        Assert.Equal("https://orvano.example.com/v1/widgets/wdg%201%2Fx", seen.Uri.AbsoluteUri);
        Assert.Equal("Bearer " + Fakes.ApiKey, seen.Header("Authorization"));
        Assert.Equal("application/json", seen.Header("Accept"));
        Assert.StartsWith("orvano-csharp/", seen.Header("User-Agent"), StringComparison.Ordinal);
        Assert.DoesNotContain('+', seen.Header("User-Agent")!);
        Assert.Null(seen.Header("Idempotency-Key"));
        Assert.Null(seen.Header("Orvano-Dry-Run"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    public async Task An_id_that_is_no_part_of_a_path_is_refused_and_sends_nothing(string value)
    {
        var handler = new FakeHandler();
        using var server = Fakes.Server(handler);

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => server.User.EndSessionAsync("usr_1", value, cancellationToken: Token));
        Assert.Contains("An ID or a name in the path", refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => server.User.EndSessionAsync(value, "ses_1", cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(() => server.Db.From("posts").FindAsync(value, cancellationToken: Token));
        Assert.Empty(handler.Seen);
    }

    [Fact]
    public async Task An_id_of_dots_and_a_slash_stays_one_part_of_the_path()
    {
        var handler = new FakeHandler().Json(200, Samples.Widget).Json(200, Samples.Widget);
        await Fakes.Fixture(handler).Widget.GetAsync("../x", Token);
        await Fakes.Fixture(handler).Widget.GetAsync("...", Token);

        Assert.Equal("https://orvano.example.com/v1/widgets/..%2Fx", handler.Seen[0].Uri.AbsoluteUri);
        Assert.Equal("https://orvano.example.com/v1/widgets/...", handler.Seen[1].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task A_project_operation_names_the_project()
    {
        var handler = new FakeHandler().Json(200, """{"data":[],"next_cursor":null}""");
        using var server = Fakes.Server(handler);
        await server.User.ListAsync(cancellationToken: Token);

        Assert.Equal(Fakes.Project, handler.Seen[0].Header("Orvano-Project"));
        Assert.Equal(Fakes.Project, server.Project);
        Assert.Equal(Fakes.Url, server.Url);
    }

    [Fact]
    public async Task An_idempotent_change_makes_one_key_for_every_attempt()
    {
        var waits = new List<TimeSpan>();
        var handler = new FakeHandler().Plain(503).Json(201, Samples.Widget);
        await Fakes.Fixture(handler, waits).Widget.CreateAsync(new CreateWidgetRequest { Name = "Gear", Dimensions = new() { Width = 1, Height = 2 } }, cancellationToken: Token);

        Assert.Equal(2, handler.Seen.Count);
        var key = handler.Seen[0].Header("Idempotency-Key");
        Assert.Equal("000102030405060708090a0b0c0d0e0f", key);
        Assert.Equal(key, handler.Seen[1].Header("Idempotency-Key"));
        Assert.Equal("application/json; charset=utf-8", handler.Seen[0].ContentType);
        Assert.Single(waits);
    }

    [Fact]
    public async Task The_callers_key_is_sent_as_given()
    {
        var handler = new FakeHandler().Json(201, Samples.Widget);
        await Fakes.Fixture(handler).Widget.CreateAsync(new CreateWidgetRequest { Name = "Gear", Dimensions = new() { Width = 1, Height = 2 } }, idempotencyKey: "mine", cancellationToken: Token);

        Assert.Equal("mine", handler.Seen[0].Header("Idempotency-Key"));
    }

    [Theory]
    [InlineData("a\r\nX-Other: 1")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("a\0b")]
    [InlineData("a\tb")]
    [InlineData("a\u007fb")]
    [InlineData("clé")]
    public async Task A_header_value_that_is_not_printable_ascii_is_refused_and_sends_nothing(string value)
    {
        var handler = new FakeHandler().Json(201, Samples.Widget).Json(200, "{}").Json(200, "{}").Empty(204);
        var fixture = Fakes.Fixture(handler);
        var widget = new CreateWidgetRequest { Name = "Gear", Dimensions = new() { Width = 1, Height = 2 } };

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => fixture.Widget.CreateAsync(widget, idempotencyKey: value, cancellationToken: Token));
        Assert.Contains("Idempotency-Key", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(value, refused.ToString(), StringComparison.Ordinal);
        refused = await Assert.ThrowsAsync<ArgumentException>(() => fixture.Gauge.ReadAsync(value, cancellationToken: Token));
        Assert.Contains("Orvano-Gauge-Token", refused.Message, StringComparison.Ordinal);
        using var server = Fakes.Server(handler);
        await Assert.ThrowsAsync<ArgumentException>(() => server.Db.From("posts").DeleteAsync("row_1", idempotencyKey: value, cancellationToken: Token));
        Assert.Empty(handler.Seen);
    }

    [Fact]
    public async Task Every_printable_ascii_character_of_a_key_is_sent_as_given()
    {
        var key = string.Concat(Enumerable.Range('!', '~' - '!' + 1).Select(c => (char)c));
        var handler = new FakeHandler().Json(201, Samples.Widget);
        await Fakes.Fixture(handler).Widget.CreateAsync(new CreateWidgetRequest { Name = "Gear", Dimensions = new() { Width = 1, Height = 2 } }, idempotencyKey: key, cancellationToken: Token);

        Assert.Equal(key, handler.Seen[0].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task A_dry_run_sends_the_header_and_no_key()
    {
        var handler = new FakeHandler().Json(200, Samples.DryRun);
        var result = await Fakes.Fixture(handler).Widget.DryRun.CreateAsync(new CreateWidgetRequest { Name = "Gear", Dimensions = new() { Width = 1, Height = 2 } }, Token);

        Assert.True(result.DryRun);
        Assert.Equal(201, result.Status);
        Assert.Equal("wdg_1", result.Result!.Id);
        Assert.Equal("widget.created", Assert.Single(result.Effects.Events).Type);
        Assert.Equal("true", handler.Seen[0].Header("Orvano-Dry-Run"));
        Assert.Null(handler.Seen[0].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task An_operation_header_never_replaces_the_sdks_own()
    {
        var handler = new FakeHandler().Json(200, "{}");
        await Fakes.Fixture(handler).Gauge.ReadAsync("token-1", xTrace: 7, cancellationToken: Token);

        Assert.Equal("token-1", handler.Seen[0].Header("Orvano-Gauge-Token"));
        Assert.Equal("7", handler.Seen[0].Header("X-Trace"));
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task A_get_retries_a_passing_failure(int status)
    {
        var handler = new FakeHandler().Plain(status).Json(200, Samples.Widget);
        await Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token);

        Assert.Equal(2, handler.Seen.Count);
    }

    [Fact]
    public async Task A_dropped_connection_is_retried_on_a_get()
    {
        var handler = new FakeHandler().Drop().Json(200, Samples.Widget);
        await Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token);

        Assert.Equal(2, handler.Seen.Count);
    }

    [Fact]
    public async Task Rate_limit_and_in_progress_are_retried_but_other_problems_are_not()
    {
        var handler = new FakeHandler().Problem(429, "rate_limit.exceeded").Problem(409, "idempotency.in_progress").Json(200, Samples.Widget);
        await Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token);
        Assert.Equal(3, handler.Seen.Count);

        var refused = new FakeHandler().Problem(429, "auth.rate_limited");
        var error = await Assert.ThrowsAsync<OrvanoApiException>(() => Fakes.Fixture(refused).Widget.GetAsync("wdg_1", Token));
        Assert.Equal("auth.rate_limited", error.Code);
        Assert.Single(refused.Seen);
    }

    [Fact]
    public async Task Attempts_stop_at_MaxAttempts()
    {
        var handler = new FakeHandler().Plain(503).Plain(503).Plain(503);
        var error = await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(handler, maxAttempts: 2).Widget.GetAsync("wdg_1", Token));

        Assert.Equal(503, error.Status);
        Assert.Equal(2, handler.Seen.Count);
    }

    [Fact]
    public async Task Retry_After_up_to_ten_seconds_is_the_wait_and_more_gives_up()
    {
        var waits = new List<TimeSpan>();
        var handler = new FakeHandler().Plain(503, "", ("Retry-After", "4")).Json(200, Samples.Widget);
        await Fakes.Fixture(handler, waits).Widget.GetAsync("wdg_1", Token);
        Assert.Equal([TimeSpan.FromSeconds(4)], waits);

        var far = new FakeHandler().Plain(503, "", ("Retry-After", "11"));
        await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(far).Widget.GetAsync("wdg_1", Token));
        Assert.Single(far.Seen);
    }

    [Fact]
    public async Task The_wait_is_equal_jitter()
    {
        var waits = new List<TimeSpan>();
        var handler = new FakeHandler().Plain(503).Plain(503).Plain(503).Plain(503).Plain(503).Json(200, Samples.Widget);
        await Fakes.Fixture(handler, waits, maxAttempts: 6).Widget.GetAsync("wdg_1", Token);

        // Half of min(5 s, 500 ms × 2^(n−1)) plus jitter 0.5 of the other half.
        Assert.Equal([375, 750, 1500, 3000, 3750], waits.Select(w => (int)w.TotalMilliseconds));
    }

    [Fact]
    public async Task A_change_without_a_key_is_never_retried()
    {
        var change = new FakeHandler().Plain(503);
        using var server = Fakes.Server(change);
        await Assert.ThrowsAsync<OrvanoResponseException>(() => server.Auth.RefreshSessionAsync(cancellationToken: Token));
        Assert.Single(change.Seen);
    }

    [Fact]
    public async Task A_secret_answer_is_retried_only_after_an_answer_that_proves_it_never_ran()
    {
        var dropped = new FakeHandler().Drop();
        await Assert.ThrowsAsync<OrvanoNetworkException>(() => Fakes.Fixture(dropped).Gadget.RevealAsync("gdg_1", cancellationToken: Token));
        Assert.Single(dropped.Seen);

        var gateway = new FakeHandler().Plain(502);
        await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(gateway).Gadget.RevealAsync("gdg_1", cancellationToken: Token));
        Assert.Single(gateway.Seen);

        var busy = new FakeHandler().Plain(503).Json(200, """{"secret":"s"}""");
        var secret = await Fakes.Fixture(busy).Gadget.RevealAsync("gdg_1", cancellationToken: Token);
        Assert.Equal("s", secret.Secret);
        Assert.Equal(2, busy.Seen.Count);
    }

    [Fact]
    public async Task A_stream_upload_is_sent_once()
    {
        var handler = new FakeHandler().Plain(503);
        using var stream = new MemoryStream([1, 2, 3]);
        var form = new AttachPictureForm { Picture = OrvanoUpload.FromStream(stream, "a.png", "image/png") };
        await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(handler).Widget.AttachPictureAsync("wdg_1", form, cancellationToken: Token));

        Assert.Single(handler.Seen);
    }

    [Fact]
    public async Task A_problem_is_an_api_exception_with_every_field()
    {
        var handler = new FakeHandler().Then((_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(
                """{"title":"Invalid","status":422,"detail":"Fix it.","code":"validation.failed","hint":"Read the docs.","docs_url":"https://docs.example/x","errors":[{"in":"body","field":"name","code":"required","detail":"Name is required."}]}""",
                System.Text.Encoding.UTF8, "application/problem+json"),
            Headers = { { "Orvano-Request-Id", "req_9" } },
        }));
        var error = await Assert.ThrowsAsync<OrvanoApiException>(() => Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token));

        Assert.Equal(422, error.Status);
        Assert.Equal("validation.failed", error.Code);
        Assert.Equal("Invalid", error.Title);
        Assert.Equal("Fix it.", error.Detail);
        Assert.Equal("Read the docs.", error.Hint);
        Assert.Equal("https://docs.example/x", error.DocsUrl);
        Assert.Equal("req_9", error.RequestId);
        Assert.Equal(new OrvanoFieldError("body", "name", "required", "Name is required."), Assert.Single(error.FieldErrors));
        Assert.DoesNotContain(Fakes.ApiKey, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_without_a_problem_is_a_response_exception()
    {
        var handler = new FakeHandler().Plain(404, "nope", ("Orvano-Request-Id", "req_2"));
        var error = await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token));

        Assert.Equal(404, error.Status);
        Assert.Equal("req_2", error.RequestId);
    }

    [Fact]
    public async Task A_refusal_whose_body_breaks_off_keeps_its_status_and_request_id()
    {
        var handler = new FakeHandler().Cut(401, ("Orvano-Request-Id", "req_3"));
        var error = await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token));

        Assert.Equal(401, error.Status);
        Assert.Equal("req_3", error.RequestId);
        Assert.Single(handler.Seen);

        var waits = new List<TimeSpan>();
        var busy = new FakeHandler().Cut(503, ("Retry-After", "4")).Json(200, Samples.Widget);
        await Fakes.Fixture(busy, waits).Widget.GetAsync("wdg_1", Token);
        Assert.Equal([TimeSpan.FromSeconds(4)], waits);

        var silent = new FakeHandler().Then((_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized) { Content = new StreamContent(new SilentStream()) }));
        error = await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(silent, timeout: TimeSpan.FromMilliseconds(50)).Widget.GetAsync("wdg_1", Token));
        Assert.Equal(401, error.Status);
    }

    [Fact]
    public async Task A_success_whose_body_breaks_off_is_a_network_exception_that_says_so()
    {
        var handler = new FakeHandler().Cut(200).Cut(200);
        var error = await Assert.ThrowsAsync<OrvanoNetworkException>(() => Fakes.Fixture(handler, maxAttempts: 2).Widget.GetAsync("wdg_1", Token));

        Assert.False(error.IsTimeout);
        Assert.Equal("The answer broke off before its end.", error.Message);
        Assert.Equal(2, handler.Seen.Count);
    }

    [Fact]
    public async Task An_answer_that_cannot_be_read_keeps_its_request_id()
    {
        async Task Check(string body, Func<FixtureServer, Task> call)
        {
            var handler = new FakeHandler().Json(200, body, ("Orvano-Request-Id", "req_4"));
            var error = await Assert.ThrowsAsync<OrvanoResponseException>(() => call(Fakes.Fixture(handler)));
            Assert.Equal("req_4", error.RequestId);
        }

        await Check("""{"data":42}""", f => f.Widget.GetAsync("wdg_1", Token));
        await Check("""{"data":42}""", f => f.Widget.ListAsync(cancellationToken: Token));
        await Check("{not json", f => f.Gauge.ReadAsync("t", cancellationToken: Token));
        await Check("""{"data":42}""", f => f.Widget.DryRun.DeleteAsync("wdg_1", Token));
    }

    [Fact]
    public async Task A_redirect_is_a_response_exception()
    {
        var handler = new FakeHandler().Plain(302, "", ("Location", "https://elsewhere.example"));
        var error = await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token));
        Assert.Equal(302, error.Status);
    }

    [Fact]
    public async Task Invalid_json_or_a_missing_field_is_a_response_exception()
    {
        var broken = new FakeHandler().Json(200, "{not json");
        await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(broken).Widget.GetAsync("wdg_1", Token));

        var missing = new FakeHandler().Json(200, """{"id":"wdg_1"}""");
        await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(missing).Widget.GetAsync("wdg_1", Token));

        var nulled = new FakeHandler().Json(200, Samples.Widget.Replace("\"name\":\"Gear\"", "\"name\":null", StringComparison.Ordinal));
        await Assert.ThrowsAsync<OrvanoResponseException>(() => Fakes.Fixture(nulled).Widget.GetAsync("wdg_1", Token));
    }

    [Fact]
    public async Task A_timeout_is_a_network_exception_that_says_so()
    {
        var handler = new FakeHandler().Hang();
        var error = await Assert.ThrowsAsync<OrvanoNetworkException>(
            () => Fakes.Fixture(handler, maxAttempts: 1, timeout: TimeSpan.FromMilliseconds(50)).Widget.GetAsync("wdg_1", Token));

        Assert.True(error.IsTimeout);
    }

    [Fact]
    public async Task The_callers_cancellation_is_never_retried_or_wrapped()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new FakeHandler().Then(async (_, token) =>
        {
            await cancel.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("unreachable");
        });
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Fakes.Fixture(handler).Widget.GetAsync("wdg_1", cancel.Token));

        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.Single(handler.Seen);
    }

    [Fact]
    public async Task No_content_and_binary_answers_read()
    {
        var handler = new FakeHandler().Empty(204).Bytes(200, [9, 8, 7]);
        var fixture = Fakes.Fixture(handler);
        await fixture.Widget.DeleteAsync("wdg_1", cancellationToken: Token);
        var bytes = await fixture.Widget.GetPictureAsync("wdg_1", Token);

        Assert.Equal(HttpMethod.Delete, handler.Seen[0].Method);
        Assert.Equal([9, 8, 7], bytes);
        Assert.Equal("*/*", handler.Seen[1].Header("Accept"));
    }

    [Fact]
    public async Task An_unknown_answer_reads_as_json()
    {
        var handler = new FakeHandler().Json(200, """{"reading":[1,"two"]}""").Json(200, "[]");
        var fixture = Fakes.Fixture(handler);
        var node = await fixture.Gauge.ReadAsync("t", cancellationToken: Token);
        Assert.Equal("two", node!["reading"]![1]!.GetValue<string>());
        Assert.IsType<JsonArray>(await fixture.Gauge.ReadAsync("t", cancellationToken: Token));
    }

    [Fact]
    public async Task A_disposed_server_refuses_calls_but_leaves_a_given_client_open()
    {
        var handler = new FakeHandler().Json(200, """{"data":[],"next_cursor":null}""");
        var options = Fakes.Options(handler);
        var server = OrvanoServer.Create(options, Fakes.Seams());
        server.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.User.ListAsync(cancellationToken: Token));
        using var response = await options.HttpClient!.GetAsync(new Uri("https://orvano.example.com/v1/users"), Token);
        Assert.True(response.IsSuccessStatusCode);
    }
}
