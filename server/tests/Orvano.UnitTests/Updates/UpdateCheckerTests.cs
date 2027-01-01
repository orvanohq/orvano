using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Updates;
using Orvano.Wire.Versions;

namespace Orvano.UnitTests.Updates;

/// <summary>
/// The update check (spec 0095, AC-1 to AC-3) against a scripted feed: which release is newest, the three headers, every
/// failure and what it keeps, the <c>ETag</c>, staleness, the minute gap, and the builds that never send.
/// </summary>
public sealed class UpdateCheckerTests : IDisposable
{
    private const string Feed = """
        [
          {"tag_name":"v0.5.0-beta.1","draft":false,"prerelease":true,"published_at":"2026-12-20T10:00:00Z"},
          {"tag_name":"v0.4.2","draft":false,"prerelease":false,"published_at":"2026-12-10T10:00:00Z"},
          {"tag_name":"v0.9.0","draft":true,"prerelease":false,"published_at":null},
          {"tag_name":"0.8.0","draft":false},
          {"tag_name":"vnext","draft":false},
          {"tag_name":"v0.4.10","draft":false,"published_at":"2026-12-12T10:00:00Z"},
          {"tag_name":"v0.4.1","draft":false,"published_at":"2026-12-01T10:00:00Z"},
          "not an object",
          {"name":"no tag","draft":false}
        ]
        """;

    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly Handler _feed = new();

    private UpdateChecker Checker(string current = "0.4.1", bool enabled = true) =>
        new(new Factory(_feed), Options.Create(new UpdatesOptions { CheckEnabled = enabled }), new UpdateCurrentVersion(current), _clock, NullLogger<UpdateChecker>.Instance);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _feed.Dispose();

    [Fact]
    public async Task A_stable_server_sees_the_newest_stable_release_with_the_upgrade_commands()
    {
        _feed.Next(200, Feed);

        var report = await Checker().GetAsync(TimeSpan.FromHours(1), Cancel);

        Assert.Equal("0.4.1", report.CurrentVersion);
        Assert.Equal("on", report.Check);
        Assert.Equal("update_available", report.Status);
        Assert.Null(report.Reason);
        Assert.Equal(_clock.Now, report.CheckedAt);
        Assert.Null(report.LastError);
        Assert.Equal("0.4.10", report.Latest!.Version);
        Assert.False(report.Latest.Prerelease);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero), report.Latest.PublishedAt);
        Assert.Equal("https://github.com/orvanohq/orvano/releases/tag/v0.4.10", report.Latest.ReleaseUrl);
        Assert.Equal(["curl -fsSL https://get.orvano.dev | sudo sh -s -- --version 0.4.10 --no-init", "sudo orvano server upgrade"], report.UpgradeCommands);
    }

    [Fact]
    public async Task A_prerelease_server_also_sees_prereleases()
    {
        _feed.Next(200, Feed);

        var report = await Checker("0.4.10-rc.1").GetAsync(TimeSpan.FromHours(1), Cancel);

        Assert.Equal("0.5.0-beta.1", report.Latest!.Version);
        Assert.True(report.Latest.Prerelease);
        Assert.Equal("update_available", report.Status);
    }

    [Fact]
    public async Task The_newest_version_running_is_up_to_date_with_no_commands()
    {
        _feed.Next(200, Feed);

        var report = await Checker("0.4.10").GetAsync(TimeSpan.FromHours(1), Cancel);

        Assert.Equal("up_to_date", report.Status);
        Assert.Equal("0.4.10", report.Latest!.Version);
        Assert.Empty(report.UpgradeCommands);
    }

    [Fact]
    public async Task The_request_carries_exactly_three_headers_and_nothing_about_the_server()
    {
        _feed.Next(200, Feed);

        await Checker().GetAsync(TimeSpan.FromHours(1), Cancel);

        var request = Assert.Single(_feed.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri(UpdatesOptions.DefaultFeedUrl), request.Uri);
        Assert.Equal(["Accept", "User-Agent", "X-GitHub-Api-Version"], request.Headers.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("application/vnd.github+json", request.Headers["Accept"]);
        Assert.Equal("2022-11-28", request.Headers["X-GitHub-Api-Version"]);
        Assert.Equal("orvano-update-check", request.Headers["User-Agent"]);
        Assert.DoesNotContain("0.4.1", string.Join(' ', request.Headers.Values) + request.Uri, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(403, "rate_limited")]
    [InlineData(429, "rate_limited")]
    [InlineData(404, "not_found")]
    [InlineData(500, "bad_answer")]
    [InlineData(302, "bad_answer")]
    public async Task A_failed_status_keeps_the_last_good_result(int status, string error)
    {
        var checker = Checker();
        _feed.Next(200, Feed);
        await checker.GetAsync(TimeSpan.FromHours(1), Cancel);
        var good = _clock.Now;
        _clock.Advance(TimeSpan.FromHours(2));
        _feed.Next(status, "{\"message\":\"secret body\"}");

        var report = await checker.GetAsync(TimeSpan.FromHours(1), Cancel);

        Assert.Equal("update_available", report.Status);
        Assert.Equal(error, report.LastError);
        Assert.Equal(good, report.CheckedAt);
        Assert.Equal("0.4.10", report.Latest!.Version);
    }

    [Fact]
    public async Task A_failure_before_any_good_check_is_check_failed()
    {
        _feed.Throw(new HttpRequestException("no route"));

        var report = await Checker().GetAsync(TimeSpan.FromHours(1), Cancel);

        Assert.Equal("unknown", report.Status);
        Assert.Equal("check_failed", report.Reason);
        Assert.Equal("unreachable", report.LastError);
        Assert.Null(report.Latest);
        Assert.Empty(report.UpgradeCommands);
    }

    [Fact]
    public async Task A_timeout_is_unreachable()
    {
        _feed.Throw(new TaskCanceledException("timed out"));

        var report = await Checker().GetAsync(TimeSpan.FromHours(1), Cancel);

        Assert.Equal("unreachable", report.LastError);
    }

    [Theory]
    [InlineData("""{"not":"an array"}""")]
    [InlineData("not json")]
    public async Task A_body_that_is_not_the_array_is_a_bad_answer(string body)
    {
        _feed.Next(200, body);

        Assert.Equal("bad_answer", (await Checker().GetAsync(TimeSpan.FromHours(1), Cancel)).LastError);
    }

    [Fact]
    public async Task A_body_over_one_mebibyte_is_a_bad_answer_with_or_without_a_length()
    {
        var huge = "[" + string.Join(',', Enumerable.Repeat("""{"tag_name":"v0.4.2","draft":false}""", 60_000)) + "]";
        Assert.True(Encoding.UTF8.GetByteCount(huge) > UpdateChecker.MaxBody * 2);
        _feed.Next(200, huge);
        var checker = Checker();
        Assert.Equal("bad_answer", (await checker.GetAsync(TimeSpan.FromHours(1), Cancel)).LastError);

        _clock.Advance(TimeSpan.FromMinutes(2));
        _feed.Next(200, huge, chunked: true);
        Assert.Equal("bad_answer", (await checker.GetAsync(TimeSpan.FromHours(1), Cancel)).LastError);
    }

    [Fact]
    public async Task A_not_modified_answer_with_the_stored_etag_keeps_the_result_and_counts_as_good()
    {
        var checker = Checker();
        _feed.Next(200, Feed, etag: "\"abc\"");
        await checker.GetAsync(TimeSpan.FromHours(1), Cancel);
        _clock.Advance(TimeSpan.FromHours(2));
        _feed.Next(304, "");

        var report = await checker.GetAsync(TimeSpan.FromHours(1), Cancel);

        Assert.Equal("\"abc\"", _feed.Requests[^1].Headers["If-None-Match"]);
        Assert.Equal("update_available", report.Status);
        Assert.Equal(_clock.Now, report.CheckedAt);
        Assert.Null(report.LastError);
    }

    [Fact]
    public async Task A_result_older_than_seven_days_is_stale()
    {
        var checker = Checker();
        _feed.Next(200, Feed);
        await checker.GetAsync(TimeSpan.FromHours(1), Cancel);
        _clock.Advance(TimeSpan.FromDays(8));
        _feed.Next(500, "");

        var report = await checker.GetAsync(TimeSpan.FromHours(1), Cancel);

        Assert.Equal("unknown", report.Status);
        Assert.Equal("stale", report.Reason);
        Assert.Equal("bad_answer", report.LastError);
        Assert.NotNull(report.CheckedAt);
    }

    [Fact]
    public async Task A_young_result_is_reused_and_a_forced_check_runs_at_most_once_a_minute()
    {
        var checker = Checker();
        _feed.Next(200, Feed);
        await checker.GetAsync(TimeSpan.FromHours(1), Cancel);
        await checker.GetAsync(TimeSpan.FromHours(1), Cancel);
        Assert.Single(_feed.Requests);

        _clock.Advance(TimeSpan.FromSeconds(30));
        var forced = await checker.GetAsync(TimeSpan.Zero, Cancel);
        Assert.Single(_feed.Requests);
        Assert.Equal(_clock.Now - TimeSpan.FromSeconds(30), forced.CheckedAt);

        _clock.Advance(TimeSpan.FromSeconds(31));
        _feed.Next(200, Feed);
        await checker.GetAsync(TimeSpan.Zero, Cancel);
        Assert.Equal(2, _feed.Requests.Count);
    }

    [Fact]
    public async Task Concurrent_reads_share_one_check()
    {
        var checker = Checker();
        var gate = new TaskCompletionSource();
        _feed.Next(200, Feed, wait: gate.Task);

        var reads = Enumerable.Range(0, 5).Select(_ => checker.GetAsync(TimeSpan.FromHours(1), Cancel)).ToList();
        gate.SetResult();
        var reports = await Task.WhenAll(reads);

        Assert.Single(_feed.Requests);
        Assert.All(reports, report => Assert.Equal("update_available", report.Status));
    }

    [Fact]
    public async Task Off_and_a_development_build_send_nothing()
    {
        var off = await Checker(enabled: false).GetAsync(TimeSpan.Zero, Cancel);
        Assert.Equal(("off", "unknown", "check_off"), (off.Check, off.Status, off.Reason));
        Assert.False(Checker(enabled: false).Sends);

        var dev = await Checker("0.3.0-dev").GetAsync(TimeSpan.Zero, Cancel);
        Assert.Equal(("on", "unknown", "not_a_release"), (dev.Check, dev.Status, dev.Reason));
        Assert.False(Checker("0.3.0-dev").Sends);

        Assert.Empty(_feed.Requests);
    }

    [Fact]
    public async Task A_read_inside_the_minute_after_a_failed_check_answers_at_once()
    {
        var checker = Checker();
        _feed.Throw(new HttpRequestException("down"));
        Assert.False(await checker.CheckNowAsync(Cancel));
        _clock.Advance(TimeSpan.FromSeconds(10));

        var report = await checker.GetAsync(TimeSpan.FromHours(1), Cancel);

        Assert.Equal("check_failed", report.Reason);
        Assert.Single(_feed.Requests);
    }

    [Fact]
    public void Newest_skips_drafts_bad_tags_and_prereleases_for_a_stable_server()
    {
        var newest = UpdateChecker.Newest(Encoding.UTF8.GetBytes(Feed), ReleaseVersion.Parse("0.4.1"));

        Assert.Equal("0.4.10", newest!.Value.Latest!.Version.ToString());
        Assert.Equal(3, newest.Value.Count);
        Assert.Null(UpdateChecker.Newest("[]"u8.ToArray(), ReleaseVersion.Parse("0.4.1"))!.Value.Latest);
        Assert.Null(UpdateChecker.Newest("{}"u8.ToArray(), ReleaseVersion.Parse("0.4.1")));
        // A tag that is no valid text makes the feed a bad answer, never an exception that ends the schedule.
        Assert.Null(UpdateChecker.Newest("""[{"draft":false,"tag_name":"v1\ud800"}]"""u8.ToArray(), ReleaseVersion.Parse("0.4.1")));
    }

    [Theory]
    [InlineData(null, false, 24, true)]
    [InlineData("", false, 24, true)]
    [InlineData("https://mirror.example/releases.json", false, 24, true)]
    [InlineData("http://feed:8080/", false, 24, false)]
    [InlineData("http://feed:8080/", true, 24, true)]
    [InlineData("ftp://feed/", true, 24, false)]
    [InlineData("releases.json", false, 24, false)]
    [InlineData("https://user:pass@mirror.example/", false, 24, false)]
    [InlineData(null, false, 0.5, false)]
    [InlineData(null, false, 24 * 8, false)]
    public void Settings_are_checked_at_startup(string? feed, bool allowHttp, double hours, bool valid)
    {
        var result = new UpdatesOptionsValidator().Validate(null, new UpdatesOptions { FeedUrl = feed, AllowHttp = allowHttp, Interval = TimeSpan.FromHours(hours) });

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
        {
            Assert.Contains("Updates:", result.FailureMessage, StringComparison.Ordinal);
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;

        public void Advance(TimeSpan by) => Now += by;
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record Sent(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers);

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Queue<Func<Task<HttpResponseMessage>>> _answers = [];

        public List<Sent> Requests { get; } = [];

        public void Next(int status, string body, string? etag = null, bool chunked = false, Task? wait = null) =>
            _answers.Enqueue(async () =>
            {
                if (wait is not null)
                {
                    await wait.ConfigureAwait(false);
                }

                var bytes = Encoding.UTF8.GetBytes(body);
                HttpContent content = chunked ? new StreamContent(new MemoryStream(bytes)) : new ByteArrayContent(bytes);
                if (chunked)
                {
                    content.Headers.ContentLength = null;
                }

                var answer = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
                if (etag is not null)
                {
                    answer.Headers.ETag = System.Net.Http.Headers.EntityTagHeaderValue.Parse(etag);
                }

                return answer;
            });

        public void Throw(Exception e) => _answers.Enqueue(() => Task.FromException<HttpResponseMessage>(e));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new Sent(request.Method, request.RequestUri!,
                request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.Ordinal)));
            return _answers.Dequeue()();
        }
    }
}
