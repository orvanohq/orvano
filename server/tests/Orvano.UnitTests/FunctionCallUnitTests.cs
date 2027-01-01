using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Permissions;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Functions.CallKeys;
using Orvano.Modules.Functions.Calls;
using Orvano.Modules.Functions.Functions;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.UnitTests;

/// <summary>The pure parts of spec 0062: the function key, header and answer filtering, log shaping, the budget and invoke rules.</summary>
public sealed class FunctionCallUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private sealed class Hmac(byte[] key) : IKeyedHash
    {
        public byte[] Compute(string purpose, ReadOnlySpan<byte> data) =>
            HMACSHA256.HashData(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(purpose)), data);
    }

    private static readonly Hmac Hash = new(RandomNumberGenerator.GetBytes(32));

    private static FunctionKey Key(int depth = 1, DateTimeOffset? expires = null, string name = "hello") =>
        new(OrganizationId.New(), ProjectId.New(), FunctionId.New(), RunId.New(), depth, expires ?? Now.AddSeconds(40), name);

    [Fact]
    public void A_function_key_reads_back_whole_and_prints_nothing_secret() // covers: AC-7
    {
        var key = Key(depth: 3, name: "send-email-2");
        var text = key.Issue(Hash);
        Assert.StartsWith("orf_", text, StringComparison.Ordinal);
        Assert.Null(FunctionKey.TryRead(text, Hash, Now, out var read));
        Assert.Equal(key with { ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(key.ExpiresAt.ToUnixTimeSeconds()) }, read);
        Assert.DoesNotContain(text, key.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(FunctionKey.Scopes, s => s == ApiScopes.AuthForwardClientIp);
    }

    [Fact]
    public void A_function_key_is_refused_when_expired_tampered_or_signed_by_another_master_key() // covers: AC-7
    {
        var text = Key().Issue(Hash);
        Assert.Equal(FunctionKeyRefusal.Expired, FunctionKey.TryRead(text, Hash, Now.AddMinutes(5), out _));
        Assert.Equal(FunctionKeyRefusal.Invalid, FunctionKey.TryRead(text, new Hmac(RandomNumberGenerator.GetBytes(32)), Now, out _));
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        var flipped = text[..(dot - 2)] + (text[dot - 2] == 'A' ? 'B' : 'A') + text[(dot - 1)..];
        Assert.Equal(FunctionKeyRefusal.Invalid, FunctionKey.TryRead(flipped, Hash, Now, out _));
        foreach (var bad in new[] { "orf_", "orf_.", "orf_abc", "ork_" + text[4..], text + "x", text.Replace(".", "", StringComparison.Ordinal), "orf_" + new string('A', 5000) })
        {
            Assert.Equal(FunctionKeyRefusal.Invalid, FunctionKey.TryRead(bad, Hash, Now, out var none));
            Assert.Null(none);
        }
    }

    [Fact]
    public void Caller_headers_lose_orvano_hop_by_hop_proxy_cookie_and_consumed_authorization() // covers: AC-5
    {
        var sent = new Dictionary<string, IReadOnlyList<string>>
        {
            ["Orvano-User-Id"] = ["usr_forged"],
            ["orvano_caller"] = ["user"],
            ["Cookie"] = ["a=b"],
            ["Connection"] = ["close, X-Hop"],
            ["X-Hop"] = ["1"],
            ["Proxy-Authorization"] = ["x"],
            ["X-Forwarded-Host"] = ["evil"],
            ["Forwarded"] = ["for=1.2.3.4"],
            ["X-Real-Ip"] = ["1.2.3.4"],
            ["Host"] = ["h"],
            ["Content-Length"] = ["3"],
            ["Authorization"] = ["Bearer ork_x"],
            ["Accept"] = ["a/b", "c/d"],
            ["X-Keep"] = ["yes"],
        };
        var (kept, problem) = CallHeaders.Forwarded(sent, consumedAuthorization: true, 64, 16384, validate: false);
        Assert.Null(problem);
        Assert.Equal(["Accept", "X-Keep"], kept!.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("a/b, c/d", kept["Accept"]);

        var (third, _) = CallHeaders.Forwarded(new Dictionary<string, IReadOnlyList<string>> { ["Authorization"] = ["Bearer theirs"] }, consumedAuthorization: false, 64, 16384, false);
        Assert.Equal("Bearer theirs", third!["Authorization"]);
    }

    private static int? StatusOf(Microsoft.AspNetCore.Http.IResult? result) => ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)result!).StatusCode;

    [Fact]
    public void Header_caps_and_bad_names_answer_their_problems() // covers: AC-2, AC-9
    {
        var many = Enumerable.Range(0, 65).ToDictionary(i => $"X-{i}", _ => (IReadOnlyList<string>)["v"]);
        Assert.Equal(431, StatusOf(CallHeaders.Forwarded(many, false, 64, 16384, false).Problem));
        var big = new Dictionary<string, IReadOnlyList<string>> { ["X-Big"] = [new string('v', 16400)] };
        Assert.Equal(431, StatusOf(CallHeaders.Forwarded(big, false, 64, 16384, false).Problem));
        foreach (var (name, value) in new[] { ("Bad Name", "v"), ("X-Ok", "line\nbreak"), ("X-Ok", "nul\0"), ("", "v") })
        {
            var one = new Dictionary<string, IReadOnlyList<string>> { [name] = [value] };
            Assert.Equal(400, StatusOf(CallHeaders.Forwarded(one, false, 64, 16384, validate: true).Problem));
        }
    }

    [Fact]
    public void An_answer_keeps_only_allowed_headers_and_redacts_the_key_and_token() // covers: AC-6
    {
        var key = "orf_secretkeyvalue.tag";
        var token = "eyJ.user.token";
        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "text/plain",
            ["Cache-Control"] = "no-cache",
            ["X-Echo"] = "before " + key + " after",
            ["X-Frame-Options"] = "ALLOWALL",
            ["X-Orvano-Thing"] = "x",
            ["X-Accel-Redirect"] = "/internal",
            ["Set-Cookie"] = "a=b",
            ["Clear-Site-Data"] = "*",
            ["Access-Control-Allow-Origin"] = "*",
            ["Strict-Transport-Security"] = "max-age=0",
            ["Orvano-Run"] = "run_forged",
            ["Location"] = "/next?t=" + token,
        };
        var kept = CallAnswers.Headers(headers, [key, token]);
        Assert.Equal(["Cache-Control", "Content-Type", "Location", "X-Echo"], kept.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("before [redacted] after", kept["X-Echo"]);
        Assert.Equal("/next?t=[redacted]", kept["Location"]);

        var body = Encoding.UTF8.GetBytes($"{{\"k\":\"{key}\",\"t\":\"{token}\"}}");
        Assert.Equal("{\"k\":\"[redacted]\",\"t\":\"[redacted]\"}", Encoding.UTF8.GetString(CallAnswers.Body(body, kept, [key, token])));
        var gzip = new Dictionary<string, string> { ["Content-Encoding"] = "gzip" };
        Assert.Equal(body, CallAnswers.Body(body, gzip, [key]));
        Assert.True(CallAnswers.HasNoBody(204, "GET"));
        Assert.True(CallAnswers.HasNoBody(200, "HEAD"));
        Assert.False(CallAnswers.IsValidStatus(99));
        Assert.False(CallAnswers.IsValidStatus(600));
    }

    [Fact]
    public void Log_lines_are_redacted_then_shaped_and_capped() // covers: AC-13
    {
        var at = Now;
        var secret = "sk_live_planted_secret";
        var key = "orf_key.tag";
        var lines = new List<SandboxLogLine>
        {
            new(at, "stdout", "plain " + secret),
            new(at, "stderr", "boom"),
            new(at, "stdout", $$"""{"level":"fatal","msg":"bad {{key}}","user":{"note":"x {{secret}}"},"n":1}"""),
            new(at, "stdout", """{"message":"no level"}"""),
            new(at, "stdout", "{\"message\":\"huge\",\"blob\":\"" + new string('z', 5000) + "\"}"),
            new(at, "stdout", """["not","an","object"]"""),
            new(at, "stdout", "short"),
        };
        var shaped = RunLogShaper.Shape(lines, executorDropped: 2, ["tiny", secret], key, null, maxBytes: 65536);
        using var doc = System.Text.Json.JsonDocument.Parse(shaped.Json);
        var all = doc.RootElement.EnumerateArray().ToList();
        Assert.DoesNotContain(secret, shaped.Json, StringComparison.Ordinal);
        Assert.DoesNotContain(key, shaped.Json, StringComparison.Ordinal);
        Assert.Equal("plain [redacted]", all[0].GetProperty("message").GetString());
        Assert.Equal("info", all[0].GetProperty("level").GetString());
        Assert.Equal("error", all[1].GetProperty("level").GetString());
        Assert.Equal("error", all[2].GetProperty("level").GetString());
        Assert.Equal("bad [redacted]", all[2].GetProperty("message").GetString());
        Assert.Equal("x [redacted]", all[2].GetProperty("fields").GetProperty("user").GetProperty("note").GetString());
        Assert.Equal(1, all[2].GetProperty("fields").GetProperty("n").GetInt32());
        Assert.Equal("info", all[3].GetProperty("level").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, all[4].GetProperty("fields").ValueKind);
        Assert.Equal("""["not","an","object"]""", all[5].GetProperty("message").GetString());
        Assert.Equal(3, shaped.Dropped);

        var capped = RunLogShaper.Shape(Enumerable.Range(0, 10).Select(i => new SandboxLogLine(at, "stdout", new string('a', 100))).ToList(), 0, [], key, null, maxBytes: 250);
        Assert.Equal(8, capped.Dropped);
    }

    [Fact]
    public void What_postgres_refuses_in_a_log_line_is_kept_in_a_form_it_takes() // covers: AC-13
    {
        var deep = "{\"message\":\"deep\",\"a\":" + new string('[', 62) + new string(']', 62) + "}";
        var lines = new List<SandboxLogLine>
        {
            new(Now, "stdout", "raw \0 nul"),
            new(Now, "stdout", """{"message":"a\u0000b","na\u0000me":{"x":["v\u0000"]},"path":"C:\\u0000"}"""),
            new(Now, "stdout", """{"message":"numbers","big":1e400000,"tiny":-1E-20000,"exponent":1e99999999999999999999,"long":1e1000,"ok":[1.5,12345678901234567890,2e+30]}"""),
            new(Now, "stdout", deep),
        };

        var shaped = RunLogShaper.Shape(lines, 0, [], "orf_k.t", null, 65536);

        using var doc = System.Text.Json.JsonDocument.Parse(shaped.Json);
        var all = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal("raw \uFFFD nul", all[0].GetProperty("message").GetString());
        Assert.Equal("a\uFFFDb", all[1].GetProperty("message").GetString());
        Assert.Equal("v\uFFFD", all[1].GetProperty("fields").GetProperty("na\uFFFDme").GetProperty("x")[0].GetString());
        Assert.Equal("C:\\u0000", all[1].GetProperty("fields").GetProperty("path").GetString());
        var numbers = all[2].GetProperty("fields");
        Assert.Equal("1e400000", numbers.GetProperty("big").GetString());
        Assert.Equal("-1E-20000", numbers.GetProperty("tiny").GetString());
        Assert.Equal("1e99999999999999999999", numbers.GetProperty("exponent").GetString());
        Assert.Equal("1e1000", numbers.GetProperty("long").GetString());
        Assert.Equal("[1.5,12345678901234567890,2e+30]", numbers.GetProperty("ok").GetRawText());
        Assert.Equal(deep, all[3].GetProperty("message").GetString());
        Assert.Equal(0, shaped.Dropped);
    }

    [Fact]
    public void A_line_whose_numbers_written_out_pass_four_times_its_limit_keeps_the_long_ones_as_strings() // covers: AC-13
    {
        static string Line(int numbers) => "{\"message\":\"m\",\"n\":[" + string.Join(',', Enumerable.Repeat("1e999", numbers)) + "],\"ok\":[1.5,1.234e-10,7]}";
        static List<System.Text.Json.JsonElement> Fields(string line, int lines, int maxBytes)
        {
            var shaped = RunLogShaper.Shape([.. Enumerable.Repeat(new SandboxLogLine(Now, "stdout", line), lines)], 0, [], "orf_k.t", null, maxBytes);
            using var doc = System.Text.Json.JsonDocument.Parse(shaped.Json);
            Assert.Equal(0, shaped.Dropped);
            return [.. doc.RootElement.EnumerateArray().Select(l => l.GetProperty("fields").Clone())];
        }

        // A few long numbers stay numbers: a line has 16 KiB, a run four times its own limit.
        Assert.Equal("1e999", Assert.Single(Fields(Line(10), 1, 65_536)).GetProperty("n")[0].GetRawText());
        Assert.All(Fields(Line(10), 20, 65_536), f => Assert.Equal("1e999", f.GetProperty("n")[0].GetRawText()));

        // Postgres's own spaces count: these fit 16 KiB without them, and logs.entries refuses a longer one.
        var dense = "{\"message\":\"m\",\"n\":[" + string.Join(',', Enumerable.Repeat("1e26", 580)) + "]}";
        Assert.Equal("1e26", Assert.Single(Fields(dense, 1, 65_536)).GetProperty("n")[0].GetString());

        foreach (var fields in Fields(Line(20), 1, 65_536).Concat(Fields(Line(10), 30, 65_536)))
        {
            Assert.All(fields.GetProperty("n").EnumerateArray(), n => Assert.Equal("1e999", n.GetString()));
            Assert.Equal("[1.5,1.234e-10,7]", fields.GetProperty("ok").GetRawText());
        }
    }

    [Fact]
    public void A_secret_in_its_json_escaped_form_is_found_too() // covers: AC-13
    {
        var secret = "pa\"ss/word<>&é";
        var escaped = System.Text.Json.JsonSerializer.Serialize(secret)[1..^1];
        var shaped = RunLogShaper.Shape([new SandboxLogLine(Now, "stdout", "{\"message\":\"" + escaped + "\"}")], 0, [secret], "orf_k.t", null, 65536);
        Assert.Contains("[redacted]", shaped.Json, StringComparison.Ordinal);
        Assert.DoesNotContain("ss/word", shaped.Json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_json_line_stays_json_when_a_sensitive_value_holds_a_quote_or_is_no_string() // covers: AC-13
    {
        var shaped = RunLogShaper.Shape(
            [
                new SandboxLogLine(Now, "stdout", """{"message":"signed in","db_password":"made\"up words","n":1}"""),
                new SandboxLogLine(Now, "stdout", """{"message":"page","next_token":5,"note":"secret='made up words'"}"""),
                new SandboxLogLine(Now, "stdout", """no json {"password":"made\"up words","n":1}"""),
            ], 0, [], "orf_k.t", null, 65536);
        using var doc = System.Text.Json.JsonDocument.Parse(shaped.Json);
        var all = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal("signed in", all[0].GetProperty("message").GetString());
        Assert.Equal("""{"db_password":"[redacted]","n":1}""", all[0].GetProperty("fields").GetRawText());
        Assert.Equal("page", all[1].GetProperty("message").GetString());
        Assert.Equal("[redacted]", all[1].GetProperty("fields").GetProperty("next_token").GetString());
        Assert.Equal("secret='[redacted]'", all[1].GetProperty("fields").GetProperty("note").GetString());
        Assert.Equal("""no json {"password":"[redacted]","n":1}""", all[2].GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("""{"message":"half a pair \ud800","password":"made-up"}""")]
    [InlineData("""{"msg":"text","note":"\udc00","password":"made-up"}""")]
    [InlineData("""{"message":"text","\ud800":1,"password":"made-up"}""")]
    [InlineData("""{"message":"text","level":"\ud800","password":"made-up"}""")]
    [InlineData("""{"message":"text","deep":[{"\ud800":"x"}],"password":"made-up"}""")]
    public void A_json_line_with_half_a_surrogate_pair_is_plain_text(string line) // covers: AC-13
    {
        var shaped = RunLogShaper.Shape([new SandboxLogLine(Now, "stderr", line), new SandboxLogLine(Now, "stdout", "next")], 0, [], "orf_k.t", null, 65536);
        using var doc = System.Text.Json.JsonDocument.Parse(shaped.Json);
        var all = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal(line.Replace("made-up", "[redacted]", StringComparison.Ordinal), all[0].GetProperty("message").GetString());
        Assert.Equal("error", all[0].GetProperty("level").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, all[0].GetProperty("fields").ValueKind);
        Assert.Equal("next", all[1].GetProperty("message").GetString());
        Assert.Equal(0, shaped.Dropped);
    }

    [Fact]
    public void The_budget_reserves_until_released_and_refuses_past_its_size()
    {
        var budget = new CallBudget(Microsoft.Extensions.Options.Options.Create(new Orvano.Modules.Functions.FunctionsOptions
        {
            Calls = new Orvano.Modules.Functions.CallOptions { MaxInFlightBytes = 100 },
        }));
        var project = ProjectId.New();
        var first = budget.Open(project);
        var other = budget.Open(ProjectId.New());
        Assert.Equal(0, budget.Held);
        Assert.True(first.TryGrow(40));
        Assert.True(first.TryGrow(20));
        Assert.False(other.TryGrow(50));
        Assert.Equal(60, budget.Held);
        first.Dispose();
        first.Dispose();
        Assert.Equal(0, budget.Held);
        Assert.False(first.TryGrow(1));
        Assert.True(other.TryGrow(100));
        other.Dispose();
        Assert.Equal(0, budget.Held);
    }

    [Fact]
    public void One_project_holds_at_most_its_share_of_the_budget() // covers: AC-2
    {
        const int MiB = 1024 * 1024;
        var calls = new Orvano.Modules.Functions.CallOptions { MaxInFlightBytes = 64 * MiB };
        Assert.Equal(16 * MiB, calls.MaxProjectInFlightBytes);

        // Never less than one largest body, as a direct call sends it.
        Assert.Equal((8 * MiB) + (64 * 1024), new Orvano.Modules.Functions.CallOptions { MaxInFlightBytes = 16 * MiB }.MaxProjectInFlightBytes);

        var budget = new CallBudget(Microsoft.Extensions.Options.Options.Create(new Orvano.Modules.Functions.FunctionsOptions { Calls = calls }));
        var project = ProjectId.New();
        using var first = budget.Open(project);
        using var second = budget.Open(project);
        using var other = budget.Open(ProjectId.New());
        Assert.True(first.TryGrow(10 * MiB));
        Assert.True(second.TryGrow(6 * MiB));
        Assert.False(second.TryGrow(1));
        Assert.True(other.TryGrow(16 * MiB));
        first.Dispose();
        Assert.True(second.TryGrow(10 * MiB));
    }

    [Fact]
    public void Invoke_rules_parse_order_refuse_owner_and_match_callers() // covers: AC-1, AC-3
    {
        var errors = new List<Orvano.Wire.Errors.FieldError>();
        var user = Guid.CreateVersion7();
        var rules = InvokeRules.Parse(["users", "any", "users", $"user:{UserId.From(user)}", "label:pro"], errors)!;
        Assert.Empty(errors);
        Assert.Equal(4, rules.Length);
        Assert.Null(InvokeRules.Parse(["owner"], errors));
        Assert.Contains(errors, e => e.Field == "invoke[0]");

        var guest = PermissionCaller.Guest;
        var pro = new PermissionCaller(CallerKind.User, Guid.CreateVersion7(), ["pro"], false);
        var plain = new PermissionCaller(CallerKind.User, Guid.CreateVersion7(), [], false);
        Assert.False(InvokeRules.Allows([], guest));
        Assert.True(InvokeRules.Allows(["any"], guest));
        Assert.True(InvokeRules.Allows(["guests"], guest));
        Assert.False(InvokeRules.Allows(["guests"], plain));
        Assert.True(InvokeRules.Allows(["users"], plain));
        Assert.False(InvokeRules.Allows(["users"], guest));
        Assert.True(InvokeRules.Allows(["label:pro"], pro));
        Assert.False(InvokeRules.Allows(["label:pro"], plain));
        Assert.True(InvokeRules.Allows([$"user:{UserId.From(user)}"], new PermissionCaller(CallerKind.User, user, [], false)));

        Assert.True(InvokeRules.Opens(["users"], ["users", "guests"]));
        Assert.False(InvokeRules.Opens(["users", "guests"], ["users"]));
        Assert.False(InvokeRules.Opens(["users"], []));
    }
}
