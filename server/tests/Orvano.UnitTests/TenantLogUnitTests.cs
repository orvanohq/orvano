using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Redaction;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Modules.Auth.AccountReset;
using Orvano.Modules.Auth.CliLogins;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Modules.Functions.CallKeys;
using Orvano.Modules.Logs;
using Orvano.Modules.Logs.Search;
using Orvano.Modules.Logs.Writing;
using Orvano.Modules.Projects.ApiKeys;
using Orvano.Modules.Realtime.Resume;
using Orvano.Modules.Webhooks.Endpoints;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The pure parts of spec 0065: the credential patterns, the entry builders, the limits, the cursor and the filters.</summary>
public sealed class TenantLogUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 30, TimeSpan.Zero);

    // Prefix constants in secret like types that are not secrets: opaque cursors.
    private static readonly string[] NotSecret = ["ins_", "rsm_"];

    private sealed class Hmac(byte[] key) : IKeyedHash
    {
        public byte[] Compute(string purpose, ReadOnlySpan<byte> data) =>
            HMACSHA256.HashData(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(purpose)), data);
    }

    private static readonly Hmac Hash = new(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void Every_marked_secret_prefix_is_covered_and_every_unmarked_one_is_known() // covers: AC-4
    {
        Assembly[] assemblies =
        [
            typeof(ApiKeySecret).Assembly, typeof(AgentTokenSecret).Assembly, typeof(RefreshToken).Assembly, typeof(WebhookSecret).Assembly,
            typeof(FunctionKey).Assembly, typeof(ResumeCursor).Assembly,
        ];
        var marked = new List<string>();
        foreach (var type in assemblies.SelectMany(a => a.GetTypes()))
        {
            if (!(type.Name.EndsWith("Secret", StringComparison.Ordinal) || type.Name.EndsWith("Token", StringComparison.Ordinal)
                || type.Name.EndsWith("Key", StringComparison.Ordinal) || type.Name.EndsWith("Codes", StringComparison.Ordinal)
                || type.Name.EndsWith("Cursor", StringComparison.Ordinal)))
            {
                continue;
            }

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Where(f => f.Name == "Prefix" && f.IsLiteral))
            {
                var prefix = (string)field.GetRawConstantValue()!;
                if (field.GetCustomAttribute<SecretPrefixAttribute>() is null)
                {
                    Assert.True(NotSecret.Contains(prefix), $"{type.Name}.Prefix ({prefix}) is neither marked [SecretPrefix] nor on the list of non secret prefixes.");
                    continue;
                }

                marked.Add(prefix);
                Assert.Contains(prefix, CredentialPatterns.Prefixes);
                var sample = prefix + new string('a', 24) + "0123456789ABCDEFGHJKMNPQ";
                Assert.Equal("x [redacted] y", CredentialPatterns.Redact($"x {sample} y"));
            }
        }

        Assert.Equal(CredentialPatterns.Prefixes.Order(StringComparer.Ordinal), marked.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_real_credential_from_each_issuer_is_blanked_whole() // covers: AC-4
    {
        var key = new FunctionKey(OrganizationId.New(), ProjectId.New(), FunctionId.New(), RunId.New(), 1, Now.AddMinutes(1), "hello").Issue(Hash);
        string[] secrets =
        [
            ApiKeySecret.Generate().Reveal(), AgentTokenSecret.Generate().Reveal(), RefreshToken.Generate().Reveal(), ResetToken.Generate().Reveal(),
            EmailToken.Generate().Reveal(), CliToken.Generate().Reveal(), WebhookSecret.New().Reveal(), key,
        ];
        foreach (var secret in secrets)
        {
            Assert.Equal("key: [redacted]!", CredentialPatterns.Redact($"key: {secret}!"));
            Assert.Equal("got [redacted] here", CredentialPatterns.Redact($"got {secret} here"));
            Assert.Equal("\"[redacted]\"", CredentialPatterns.Redact($"\"{secret}\""));
        }
    }

    [Theory]
    [InlineData("token eyJhbGciOiJFUzI1NiJ9.eyJzdWIiOiJ1c3IifQ.c2ln end", "token [redacted] end")]
    [InlineData("Authorization: Bearer abc.def", "Authorization: Bearer [redacted]")]
    [InlineData("authorization: basic dXNlcjpwYXNz", "authorization: basic [redacted]")]
    [InlineData("Cookie: a=b; c=d", "Cookie: [redacted]")]
    [InlineData("set-cookie: session=1", "set-cookie: [redacted]")]
    [InlineData("password=hunter2 next", "password=[redacted] next")]
    [InlineData("{\"secret\": \"s3\"}", "{\"secret\": \"[redacted]\"}")]
    [InlineData("API_KEY: x1", "API_KEY: [redacted]")]
    [InlineData("postgres://app:pw@db:5432/x", "postgres://app:[redacted]@db:5432/x")]
    [InlineData("GET https://h/f?expires=1&signature=abc&x=1", "GET https://h/f?expires=1&signature=[redacted]&x=1")]
    [InlineData("https://h/cb?token=t1#frag", "https://h/cb?token=[redacted]#frag")]
    [InlineData("nothing secret here", "nothing secret here")]
    public void The_patterns_blank_the_credential_and_keep_the_rest(string text, string expected) => // covers: AC-4
        Assert.Equal(expected, CredentialPatterns.Redact(text));

    [Fact]
    public void Sensitive_field_names_hide_their_whole_value_and_other_strings_pass_the_patterns() // covers: AC-4
    {
        var json = """{"Api-Key":"abc","password":{"nested":1},"user":"u1","note":"Bearer xyz","list":["ork_0123456789abcdefghjkmnpq"],"n":3}""";
        using var redacted = JsonDocument.Parse(CredentialPatterns.RedactJson(json)!);
        var root = redacted.RootElement;
        Assert.Equal("[redacted]", root.GetProperty("Api-Key").GetString());
        Assert.Equal("[redacted]", root.GetProperty("password").GetString());
        Assert.Equal("u1", root.GetProperty("user").GetString());
        Assert.Equal("Bearer [redacted]", root.GetProperty("note").GetString());
        Assert.Equal("[redacted]", root.GetProperty("list")[0].GetString());
        Assert.Equal(3, root.GetProperty("n").GetInt32());
        Assert.Null(CredentialPatterns.RedactJson("[1]"));
    }

    [Theory]
    [InlineData("db_password")]
    [InlineData("DB-Password")]
    [InlineData("next_page_token")]
    [InlineData("x-api-key")]
    [InlineData("awsSecretAccessKey")]
    [InlineData("stripe_secret_key")]
    [InlineData("pwd")]
    [InlineData("passphrase")]
    public void A_member_name_that_ends_with_a_sensitive_one_hides_its_value(string name) => // covers: AC-4
        Assert.Equal($$"""{"{{name}}":"[redacted]"}""", CredentialPatterns.RedactJson($$"""{"{{name}}":"made up"}"""));

    [Theory]
    [InlineData("token_count")]
    [InlineData("input_tokens")]
    [InlineData("password_reset_sent")]
    [InlineData("secretary")]
    [InlineData("cookies_enabled")]
    [InlineData("key")]
    public void A_member_name_that_only_holds_a_sensitive_word_keeps_its_value(string name) => // covers: AC-4
        Assert.Equal($$"""{"{{name}}":"made up"}""", CredentialPatterns.RedactJson($$"""{"{{name}}":"made up"}"""));

    [Fact]
    public void The_whole_set_runs_over_a_pathological_8_KiB_line_in_linear_time() // covers: AC-4
    {
        string[] lines =
        [
            string.Concat(Enumerable.Repeat("password=", 8 * 1024 / 9)),
            "ork_" + new string('a', 8 * 1024),
            string.Concat(Enumerable.Repeat("eyJ.", 8 * 1024 / 4)),
            string.Concat(Enumerable.Repeat("?key=&", 8 * 1024 / 6)),
            "Bearer " + new string(' ', 8 * 1024),
            "://" + string.Concat(Enumerable.Repeat("a:", 8 * 1024 / 2)),
            string.Concat(Enumerable.Repeat("://:", 8 * 1024 / 4)),
            "://:" + new string('@', 8 * 1024),
            string.Concat(Enumerable.Repeat("a-", 8 * 1024 / 2)),
            string.Concat(Enumerable.Repeat("secret_access_", 8 * 1024 / 14)),
            "password=\"" + string.Concat(Enumerable.Repeat("\\\"", 8 * 1024 / 2)),
            string.Concat(Enumerable.Repeat("token='", 8 * 1024 / 7)),
            "password" + new string('\\', 8 * 1024),
            "password:" + new string('\\', 8 * 1024),
            "token\\\":\\\"" + new string('\\', 8 * 1024),
            string.Concat(Enumerable.Repeat("\\\"token\\\":\\\"", 8 * 1024 / 12)),
        ];
        foreach (var line in lines)
        {
            CredentialPatterns.Redact(line);
        }

        foreach (var line in lines)
        {
            // The fastest of five: a busy machine can hold up any one of them, and a slow pattern is slow in all.
            var fastest = Enumerable.Range(0, 5).Min(_ =>
            {
                var watch = Stopwatch.StartNew();
                CredentialPatterns.Redact(line);
                return watch.ElapsedMilliseconds;
            });
            Assert.True(fastest < 50, $"A pathological line took {fastest} ms.");
        }
    }

    [Theory]
    [InlineData(200, null, "info", "GET /v1/things/{id} 200 in 12 ms")]
    [InlineData(404, "thing.not_found", "warn", "GET /v1/things/{id} 404 in 12 ms (thing.not_found)")]
    [InlineData(503, "service.unavailable", "error", "GET /v1/things/{id} 503 in 12 ms (service.unavailable)")]
    public void A_request_entry_is_built_from_its_typed_fields_only(int status, string? code, string level, string message) // covers: AC-1, AC-3
    {
        var entry = TenantLogEntry.Request(ProjectId.New(), Now, RequestId.New(), "GET", "/v1/things/{id}", "thing.get", status, 12, code, ActorType.Anonymous, Guid.NewGuid());
        Assert.Equal(message, entry.Message);
        Assert.Equal(level, LogsMetrics.LevelName(entry.Level));
        Assert.Null(entry.ActorId);
        Assert.Null(entry.FieldsJson);
    }

    [Fact]
    public void Text_is_cleaned_of_nul_and_lone_surrogates_and_cut_on_a_code_point() // covers: AC-8
    {
        var projectId = ProjectId.New();
        var line = TenantLogEntry.FunctionLine(projectId, FunctionId.New(), RunId.New(), null, null, null, Now, "stdout", TenantLogLevel.Info,
            "a\0b\uD800c", null);
        Assert.Equal("ab\uFFFDc", line.Message);

        var emoji = string.Concat(Enumerable.Repeat("😀", 3000));
        var cut = TenantLogEntry.FunctionLine(projectId, FunctionId.New(), RunId.New(), null, null, null, Now, "stdout", TenantLogLevel.Info, emoji, null);
        Assert.True(Encoding.UTF8.GetByteCount(cut.Message) <= TenantLogEntry.MaxMessageBytes);
        Assert.EndsWith("😀…", cut.Message, StringComparison.Ordinal);

        using var big = JsonDocument.Parse($$"""{"a":"{{new string('x', 5000)}}"}""");
        Assert.Null(TenantLogEntry.FunctionLine(projectId, FunctionId.New(), RunId.New(), null, null, null, Now, "stdout", TenantLogLevel.Info, "m", big.RootElement).FieldsJson);
        using var nul = JsonDocument.Parse("""{"a":"x\u0000y","b":"\ud800"}""");
        var fields = TenantLogEntry.FunctionLine(projectId, FunctionId.New(), RunId.New(), null, null, null, Now, "stdout", TenantLogLevel.Info, "m", nul.RootElement).FieldsJson!;
        Assert.DoesNotContain("\\u0000", fields, StringComparison.Ordinal);
        Assert.DoesNotContain("\\ud800", fields, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{"a\u0000b":"x\u0000y"}""", """{"ab":"xy"}""")]
    [InlineData("""{"path":"C:\\u0000"}""", """{"path":"C:\\u0000"}""")]
    [InlineData("""{"path":"C:\\u0000\u0000"}""", """{"path":"C:\\u0000"}""")]
    public void Fields_lose_a_nul_and_keep_a_backslash_before_the_same_letters(string sent, string kept) // covers: AC-8
    {
        using var fields = JsonDocument.Parse(sent);

        Assert.Equal(kept, TenantLogEntry.FunctionLine(ProjectId.New(), FunctionId.New(), RunId.New(), null, null, null, Now, "stdout", TenantLogLevel.Info, "m",
            fields.RootElement).FieldsJson);
    }

    [Fact]
    public void A_run_end_names_its_outcome_and_the_dropped_lines() // covers: AC-2
    {
        var runId = RunId.New();
        var ok = TenantLogEntry.RunEnded(ProjectId.New(), FunctionId.New(), runId, null, null, null, Now, "ok", 201, 30, 0);
        Assert.Equal($"run {runId} ok with status 201", ok.Message);
        Assert.Equal(TenantLogLevel.Info, ok.Level);
        var timeout = TenantLogEntry.RunEnded(ProjectId.New(), FunctionId.New(), runId, null, null, null, Now, "timeout", null, 5000, 7);
        Assert.Equal($"run {runId} timeout after 5000 ms (7 lines dropped)", timeout.Message);
        Assert.Equal(TenantLogLevel.Error, timeout.Level);
        Assert.Null(timeout.Status);
    }

    [Fact]
    public void Each_share_drops_past_its_limit_with_its_reason_and_one_notice_names_the_minute() // covers: AC-9
    {
        var limits = new ProjectLogLimits(Options.Create(new LogsOptions { Limits = new LogLimitsOptions { ApiPerMinute = 3, GuestPerMinute = 1, FunctionsPerMinute = 2, PerDay = 100 } }));
        var projectId = ProjectId.New();
        TenantLogEntry Api(ActorType? actor) => TenantLogEntry.Request(projectId, Now, RequestId.New(), "GET", "/r", "r.get", 200, 1, null, actor, Guid.NewGuid());
        TenantLogEntry Line() => TenantLogEntry.FunctionLine(projectId, FunctionId.New(), RunId.New(), null, null, null, Now, "stdout", TenantLogLevel.Info, "m", null);

        Assert.Null(limits.Admit(Api(null), Now));
        Assert.Equal(DropReasons.GuestLimit, limits.Admit(Api(ActorType.Anonymous), Now));
        Assert.Null(limits.Admit(Api(ActorType.ApiKey), Now));
        Assert.Null(limits.Admit(Api(ActorType.Account), Now));
        Assert.Equal(DropReasons.ApiLimit, limits.Admit(Api(ActorType.Account), Now));
        Assert.Null(limits.Admit(Line(), Now));
        Assert.Null(limits.Admit(Line(), Now));
        Assert.Equal(DropReasons.FunctionsLimit, limits.Admit(Line(), Now));
        limits.CountRateLimited(projectId, Now);

        Assert.Empty(limits.CollectNotices(Now));
        var (notice, drops) = Assert.Single(limits.CollectNotices(Now.AddMinutes(1)));
        Assert.Equal(TenantLogService.Logs, notice.Service);
        Assert.Equal(TenantLogLevel.Warn, notice.Level);
        Assert.Equal(new TenantLogDrops(1, 1, 1, 0, 0, 0, 1), drops);
        Assert.Contains("1 api entries over this project's limit of 3 a minute", notice.Message, StringComparison.Ordinal);
        Assert.Contains("1 requests were refused with rate_limit.exceeded", notice.Message, StringComparison.Ordinal);
        Assert.Empty(limits.CollectNotices(Now.AddMinutes(2)));

        // A new minute has fresh shares; the notice itself is never limited.
        Assert.Null(limits.Admit(Api(ActorType.Account), Now.AddMinutes(1)));
        Assert.Null(limits.Admit(notice, Now.AddMinutes(1)));
    }

    [Fact]
    public void The_day_and_process_caps_drop_and_idle_projects_are_forgotten() // covers: AC-9
    {
        var limits = new ProjectLogLimits(Options.Create(new LogsOptions { Limits = new LogLimitsOptions { PerDay = 2, ProcessPerMinute = 3 } }));
        var (a, b) = (ProjectId.New(), ProjectId.New());
        TenantLogEntry Api(ProjectId project) => TenantLogEntry.Request(project, Now, RequestId.New(), "GET", "/r", "r.get", 200, 1, null, ActorType.Account, Guid.NewGuid());

        Assert.Null(limits.Admit(Api(a), Now));
        Assert.Null(limits.Admit(Api(a), Now));
        Assert.Equal(DropReasons.DayLimit, limits.Admit(Api(a), Now));
        Assert.Null(limits.Admit(Api(b), Now));
        Assert.Equal(DropReasons.ProcessLimit, limits.Admit(Api(b), Now));
        Assert.Equal(2, limits.CollectNotices(Now.AddMinutes(1)).Count);

        // Past the daily limit, a second notice waits an hour.
        Assert.Equal(DropReasons.DayLimit, limits.Admit(Api(a), Now.AddMinutes(1)));
        Assert.Empty(limits.CollectNotices(Now.AddMinutes(2)));
        Assert.Single(limits.CollectNotices(Now.AddMinutes(62)));

        // An idle spell does not start the day again: the counts stay until the UTC day is over, then go with it.
        limits.CollectNotices(Now.AddMinutes(90));
        Assert.Equal(DropReasons.DayLimit, limits.Admit(Api(a), Now.AddMinutes(90)));
        Assert.Null(limits.Admit(Api(b), Now.AddMinutes(90)));
        Assert.Equal(DropReasons.DayLimit, limits.Admit(Api(b), Now.AddMinutes(101)));
        limits.CollectNotices(Now.AddDays(1));
        Assert.Equal(0, limits.TrackedProjects);
        Assert.Null(limits.Admit(Api(a), Now.AddDays(1)));
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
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

        public void Dispose()
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }

    [Fact]
    public void A_full_buffer_drops_without_waiting_or_throwing_and_the_project_hears_of_it_next_minute() // covers: AC-8, AC-9
    {
        var options = Options.Create(new LogsOptions { Buffer = new LogBufferOptions { Capacity = 2 } });
        var clock = new Clock(Now);
        using var meters = new Meters();
        var buffer = new TenantLogBuffer(options, new ProjectLogLimits(options), new LogsMetrics(meters), clock);
        var projectId = ProjectId.New();
        TenantLogEntry Api() => TenantLogEntry.Request(projectId, Now, RequestId.New(), "GET", "/r", "r.get", 200, 1, null, ActorType.Account, Guid.NewGuid());

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 5; i++)
        {
            buffer.Write(Api());
        }

        buffer.Write(null!);
        Assert.True(watch.ElapsedMilliseconds < 1000, "Writing to a full buffer waited.");
        Assert.Equal(2, buffer.Depth);

        // The notice waits while the buffer is full, and goes in once there is room.
        clock.Now = Now.AddMinutes(1);
        buffer.OfferNotices();
        Assert.Equal(2, buffer.Depth);
        Assert.True(buffer.Reader.TryRead(out _));
        buffer.OfferNotices();
        Assert.Equal(2, buffer.Depth);
        Assert.True(buffer.Reader.TryRead(out _));
        Assert.True(buffer.Reader.TryRead(out var notice));
        Assert.Equal(TenantLogService.Logs, notice!.Service);
        Assert.Contains("3 entries while this server's log buffer was full", notice.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(62)] // the same day, when the day notices' hour is over
    [InlineData(13 * 60)] // the next day, when the project's counters are forgotten
    public void A_notice_the_full_buffer_refuses_keeps_its_time_and_goes_in_at_the_next_room(int minutes) // covers: AC-9
    {
        var options = Options.Create(new LogsOptions { Buffer = new LogBufferOptions { Capacity = 2 }, Limits = new LogLimitsOptions { PerDay = 1 } });
        var clock = new Clock(Now);
        using var meters = new Meters();
        var buffer = new TenantLogBuffer(options, new ProjectLogLimits(options), new LogsMetrics(meters), clock);
        var past = ProjectId.New();
        TenantLogEntry Api() => TenantLogEntry.Request(past, clock.Now, RequestId.New(), "GET", "/r", "r.get", 200, 1, null, ActorType.Account, Guid.NewGuid());

        // Past its day cap, the project hears of it once, and the next minute's loss waits for the hour.
        buffer.Write(Api());
        buffer.Write(Api());
        clock.Now = Now.AddMinutes(1);
        buffer.OfferNotices();
        buffer.Write(Api());
        clock.Now = Now.AddMinutes(2);
        buffer.OfferNotices();
        Assert.Equal(2, buffer.Depth);

        // The notice is due but the buffer is still full, so it is put back; with room it goes in with its own time.
        clock.Now = Now.AddMinutes(minutes);
        buffer.OfferNotices();
        Assert.True(buffer.Reader.TryRead(out _));
        Assert.True(buffer.Reader.TryRead(out _));
        buffer.OfferNotices();
        Assert.True(buffer.Reader.TryRead(out var notice));
        Assert.Equal(TenantLogService.Logs, notice!.Service);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 12, 2, 0, TimeSpan.Zero), notice.At);
    }

    [Fact]
    public void A_cursor_reads_back_for_its_project_and_caller_only() // covers: AC-6
    {
        var project = ProjectId.New();
        var actor = new Actor(ActorType.Account, Guid.NewGuid(), null);
        var place = new LogPlace(LogCursor.Micros(Now), 42, LogCursor.Micros(Now.AddHours(-1)), LogCursor.Micros(Now));
        var first = Page("");
        var next = first.ToPage([1, 2], _ => LogCursor.Keys(Hash, project, actor, place)).NextCursor!;
        Assert.NotNull(next);
        first = Page("");

        Assert.Equal(place, LogCursor.Read(Hash, project, actor, Page(next)));
        Assert.Null(LogCursor.Read(Hash, project, actor, first));
        Assert.Throws<ApiException>(() => LogCursor.Read(Hash, ProjectId.New(), actor, Page(next)));
        Assert.Throws<ApiException>(() => LogCursor.Read(Hash, project, actor with { Id = Guid.NewGuid() }, Page(next)));
        Assert.Throws<ApiException>(() => LogCursor.Read(new Hmac(RandomNumberGenerator.GetBytes(32)), project, actor, Page(next)));
        Assert.Throws<ApiException>(() => Page(next, "level=warn"));

        static PageRequest Page(string cursor, string filters = "")
        {
            var context = new DefaultHttpContext();
            context.Request.Path = "/v1/logs";
            var query = string.Join('&', new[] { "limit=1", filters, cursor.Length > 0 ? "cursor=" + cursor : "" }.Where(p => p.Length > 0));
            context.Request.QueryString = new QueryString("?" + query);
            return PageRequest.BindAsync(context, null!).AsTask().GetAwaiter().GetResult()!;
        }
    }

    [Fact]
    public void Filters_escape_like_text_and_answer_every_bad_value() // covers: AC-6
    {
        Assert.Equal(@"%50\% off \_ c:\\x%", LogFilters.LikePattern(@"50% off _ c:\x"));
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?level=warn&order=asc");
        var filters = LogFilters.Parse(context.Request.Query);
        Assert.Equal(["warn", "error"], filters.LevelSet!);
        Assert.True(filters.Ascending);

        // A time before 1970 is refused, so taking the default range off it can never leave the calendar.
        foreach (var name in new[] { "since", "until" })
        {
            context.Request.QueryString = new QueryString($"?{name}=0001-01-01T00:00:00Z");
            var early = Assert.Throws<ApiException>(() => LogFilters.Parse(context.Request.Query));
            Assert.Equal((name, "invalid_value"), (early.Errors!.Single().Field, early.Errors!.Single().Code));
        }

        context.Request.QueryString = new QueryString("?until=1970-01-01T00:00:00Z");
        Assert.Equal(DateTimeOffset.UnixEpoch, LogFilters.Parse(context.Request.Query).Until);

        context.Request.QueryString = new QueryString("?service=db&level=loud&request_id=nope&function=req_x&since=yesterday&q=");
        var error = Assert.Throws<ApiException>(() => LogFilters.Parse(context.Request.Query));
        Assert.Equal(6, error.Errors!.Count);
    }
}
