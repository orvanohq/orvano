using System.Net;
using System.Text.Json;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.RateLimiting;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Json;

namespace Orvano.UnitTests;

/// <summary>The pure parts of spec 0006: the code grammar, the catalog, timestamps, cursors, keys and the window limiter.</summary>
public sealed class ApiConventionTests
{
    private static readonly JsonSerializerOptions Timestamps = new() { Converters = { new UtcTimestampConverter() } };

    // ---- AC-2: codes ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("route.not_found", true)]
    [InlineData("rate_limit.exceeded", true)]
    [InlineData("a1.b2", true)]
    [InlineData("Route.not_found", false)]
    [InlineData("route.notFound", false)]
    [InlineData("route", false)]
    [InlineData("route.not.found", false)]
    [InlineData("1route.x", false)]
    [InlineData("route-x.y", false)]
    [InlineData("", false)]
    public void A_code_is_area_dot_reason_in_lowercase_snake_case(string code, bool valid) =>
        Assert.Equal(valid, ErrorDefinition.IsValidCode(code));

    [Fact]
    public void Every_platform_code_follows_the_grammar_and_has_a_hint()
    {
        Assert.All(PlatformErrors.All, d =>
        {
            Assert.True(ErrorDefinition.IsValidCode(d.Code), d.Code);
            Assert.False(string.IsNullOrWhiteSpace(d.DefaultHint));
            Assert.False(string.IsNullOrWhiteSpace(d.Description));
            Assert.Equal("https://orvano.dev/errors/" + d.Code, d.Type);
        });
        Assert.Equal(PlatformErrors.All.Count, PlatformErrors.All.Select(d => d.Code).Distinct().Count());
    }

    [Fact]
    public void The_catalog_refuses_a_repeated_code_and_a_malformed_one()
    {
        var duplicate = Assert.Throws<InvalidOperationException>(() => new ErrorCatalog([
            new ErrorRegistration([.. PlatformErrors.All]),
            new ErrorRegistration([new ErrorDefinition("route.not_found", 404, "Again", "Again.", "Hint.")]),
        ]));
        var malformed = Assert.Throws<InvalidOperationException>(() => new ErrorCatalog([
            new ErrorRegistration([new ErrorDefinition("Bad.code", 400, "Bad", "Bad.", "Hint.")]),
        ]));

        Assert.Contains("route.not_found", duplicate.Message, StringComparison.Ordinal);
        Assert.Contains("Bad.code", malformed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_catalog_refuses_a_code_without_a_description()
    {
        var empty = Assert.Throws<InvalidOperationException>(() => new ErrorCatalog([
            new ErrorRegistration([new ErrorDefinition("probe.silent", 400, "Silent", " ", "Hint.")]),
        ]));

        Assert.Equal("The error code 'probe.silent' needs a description.", empty.Message);
    }

    [Fact]
    public void The_catalog_knows_only_the_exact_definitions_it_was_given()
    {
        var catalog = new ErrorCatalog([new ErrorRegistration([.. PlatformErrors.All])]);

        Assert.True(catalog.IsRegistered(PlatformErrors.RouteNotFound));
        Assert.False(catalog.IsRegistered(new ErrorDefinition("probe.unknown", 400, "No", "No.", "No.")));
        Assert.False(catalog.IsRegistered(PlatformErrors.RouteNotFound with { Status = 410 }));
    }

    [Fact]
    public void A_problem_without_errors_leaves_the_field_out()
    {
        var problem = new Problem("t", "T", 400, "a.b", "d", "h", "u", Orvano.Wire.Ids.RequestId.New(), null);

        var json = JsonSerializer.Serialize(problem, OrvanoJsonContext.Default.Problem);

        Assert.DoesNotContain("errors", json, StringComparison.Ordinal);
        Assert.Contains("\"docs_url\":\"u\"", json, StringComparison.Ordinal);
    }

    // ---- AC-22: the errors page has an anchor for every platform code -----------------------------------------

    [Fact]
    public void The_errors_docs_page_has_an_anchor_for_every_platform_code()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "website", "src", "content", "docs", "docs", "api", "errors.mdx"));
        var codes = PlatformErrors.All.Select(d => d.Code).Append("console.not_built");

        // Prettier wraps a long tag across lines, so the match allows any whitespace between the tag and its code.
        var missing = codes.Where(code => !System.Text.RegularExpressions.Regex.IsMatch(
            page, $"(<ErrorCode\\s+code|\\bid)=\"{System.Text.RegularExpressions.Regex.Escape(code)}\"")).ToList();

        Assert.True(missing.Count == 0, "No anchor on the errors page for: " + string.Join(", ", missing));
    }

    // ---- AC-5: timestamps -------------------------------------------------------------------------------------

    [Fact]
    public void Timestamps_are_written_as_utc_with_six_fraction_digits()
    {
        var value = new DateTimeOffset(2026, 11, 29, 16, 4, 5, TimeSpan.FromHours(1)).AddTicks(1_234_567);

        Assert.Equal("\"2026-11-29T15:04:05.123456Z\"", JsonSerializer.Serialize(value, Timestamps));
    }

    [Theory]
    [InlineData("2026-11-29T15:04:05Z", true)]
    [InlineData("2026-11-29T15:04:05.123456Z", true)]
    [InlineData("2026-11-29T16:04:05+01:00", true)]
    [InlineData("2026-11-29T10:04:05-0500", true)]
    [InlineData("2026-11-29T15:04:05", false)]
    [InlineData("2026-11-29", false)]
    [InlineData("yesterday", false)]
    public void A_timestamp_in_a_request_must_carry_an_offset_or_z(string text, bool valid)
    {
        var read = Record.Exception(() => JsonSerializer.Deserialize<DateTimeOffset>($"\"{text}\"", Timestamps));

        Assert.Equal(valid, read is null);
    }

    // ---- AC-6: the closest field ------------------------------------------------------------------------------

    [Theory]
    [InlineData("autor_id", "author_id", 1)]
    [InlineData("name", "name", 0)]
    [InlineData("kitten", "sitting", 3)]
    public void The_edit_distance_counts_single_character_changes(string a, string b, int distance) =>
        Assert.Equal(distance, JsonBodyFailures.EditDistance(a, b));

    // ---- AC-10: cursors ---------------------------------------------------------------------------------------

    [Fact]
    public void A_cursor_round_trips_and_belongs_to_its_fingerprint_only()
    {
        var cursor = Cursor.Encode("abcd", ["prj_x", 42, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)]);

        var keys = Cursor.Decode(cursor, "abcd", 1024);

        Assert.NotNull(keys);
        Assert.Equal(["\"prj_x\"", "42", "\"2026-01-02T03:04:05.000000Z\""], keys.Select(k => k.GetRawText()));
        Assert.Null(Cursor.Decode(cursor, "other", 1024));
        Assert.Null(Cursor.Decode(cursor, "abcd", 10));
        Assert.Null(Cursor.Decode("not base64url!", "abcd", 1024));
        Assert.DoesNotContain('=', cursor);
    }

    [Theory]
    [InlineData("""{"v":2,"f":"abcd","k":[]}""")]
    [InlineData("""{"f":"abcd","k":[]}""")]
    [InlineData("""{"v":1,"f":"abcd","k":[{"a":1}]}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""not json""")]
    public void A_cursor_with_the_wrong_shape_does_not_decode(string json) =>
        Assert.Null(Cursor.Decode(System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(json)), "abcd", 1024));

    // ---- AC-11: keys ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("a", true)]
    [InlineData("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b", true)]
    [InlineData("!~", true)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("tab\t", false)]
    [InlineData("é", false)]
    public void A_key_is_1_to_255_visible_ascii_characters(string key, bool valid) =>
        Assert.Equal(valid, IdempotencyMiddleware.IsValidKey(key));

    [Fact]
    public void A_key_of_256_characters_is_too_long() =>
        Assert.False(IdempotencyMiddleware.IsValidKey(new string('k', 256)));

    // ---- AC-18: caller keys and the window -------------------------------------------------------------------

    [Theory]
    [InlineData("203.0.113.9", "ip:203.0.113.9")]
    [InlineData("::ffff:203.0.113.9", "ip:203.0.113.9")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "ip:2001:db8:1:2::")]
    public void An_address_is_counted_by_itself_or_by_its_ipv6_64(string address, string key) =>
        Assert.Equal(key, CallerKeys.ForAddress(IPAddress.Parse(address)));

    [Fact]
    public void An_unknown_address_has_its_own_key() => Assert.Equal("ip:unknown", CallerKeys.ForAddress(null));

    [Fact]
    public void The_window_starts_at_the_first_request_and_its_lease_always_knows_the_reset()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        using var limiter = new WindowLimiter(2, TimeSpan.FromMinutes(1), clock);

        var first = (WindowLease)limiter.AttemptAcquire();
        clock.Now += TimeSpan.FromSeconds(30.2);
        var second = (WindowLease)limiter.AttemptAcquire();
        var third = (WindowLease)limiter.AttemptAcquire();

        Assert.True(first.IsAcquired);
        Assert.Equal((2, 1, 60), (first.Limit, first.Remaining, first.ResetSeconds));
        Assert.Equal((true, 0, 30), (second.IsAcquired, second.Remaining, second.ResetSeconds));
        Assert.False(third.IsAcquired);
        Assert.Null(limiter.IdleDuration);

        clock.Now += TimeSpan.FromSeconds(40);
        Assert.NotNull(limiter.IdleDuration);
        var fresh = (WindowLease)limiter.AttemptAcquire();
        Assert.Equal((true, 1, 60), (fresh.IsAcquired, fresh.Remaining, fresh.ResetSeconds));
    }

    private static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Orvano.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (with Orvano.slnx) was not found above the test binaries.");
    }

    private sealed class FixedClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
