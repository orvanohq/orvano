using Orvano.Executor.Api;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>The site request input rules (spec 0082, AC-9 and AC-11).</summary>
public sealed class SiteRequestRulesTests
{
    [Fact]
    public void A_good_request_passes() => SiteRequestRules.Check(Request(), new SandboxSettings());

    [Fact]
    public void Any_method_token_but_connect_and_trace_passes()
    {
        foreach (var method in new[] { "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "PROPFIND" })
        {
            SiteRequestRules.Check(Request() with { Request = Request().Request with { Method = method } }, new SandboxSettings());
        }
    }

    [Fact]
    public void Repeated_header_names_pass_as_separate_pairs()
    {
        var headers = new List<SandboxHeader> { new("Cookie", "a=1"), new("Cookie", "b=2"), new("Accept", "*/*") };
        SiteRequestRules.Check(Request() with { Request = Request().Request with { Headers = headers } }, new SandboxSettings());
    }

    public static TheoryData<string, string> Bad => new()
    {
        { "no request", "invalid_request" },
        { "project", "invalid_request" },
        { "image", "invalid_request" },
        { "key function", "invalid_request" },
        { "key environment", "invalid_request" },
        { "method connect", "invalid_request" },
        { "method trace", "invalid_request" },
        { "method space", "invalid_request" },
        { "path relative", "invalid_request" },
        { "path space", "invalid_request" },
        { "path control", "invalid_request" },
        { "query space", "invalid_request" },
        { "target long", "invalid_request" },
        { "host empty", "invalid_request" },
        { "host slash", "invalid_request" },
        { "host userinfo", "invalid_request" },
        { "host long", "invalid_request" },
        { "header name", "invalid_request" },
        { "header newline", "invalid_request" },
        { "header host", "invalid_request" },
        { "header content length", "invalid_request" },
        { "header transfer encoding", "invalid_request" },
        { "header connection", "invalid_request" },
        { "header proxy", "invalid_request" },
        { "header sandbox call", "invalid_request" },
        { "headers many", "invalid_request" },
        { "env name", "invalid_request" },
        { "env nul", "invalid_request" },
        { "env port", "invalid_request" },
        { "env node options", "invalid_request" },
        { "env hostname", "invalid_request" },
        { "env orvano", "invalid_request" },
        { "env many", "invalid_request" },
        { "memory low", "limit_out_of_range" },
        { "memory high", "limit_out_of_range" },
        { "cpus nan", "limit_out_of_range" },
        { "timeout low", "limit_out_of_range" },
        { "timeout high", "limit_out_of_range" },
        { "duration below timeout", "limit_out_of_range" },
        { "duration high", "limit_out_of_range" },
        { "instances zero", "limit_out_of_range" },
        { "instances high", "limit_out_of_range" },
        { "per instance zero", "limit_out_of_range" },
        { "per instance high", "limit_out_of_range" },
        { "body negative", "limit_out_of_range" },
        { "body high", "limit_out_of_range" },
    };

    [Theory]
    [MemberData(nameof(Bad))]
    public void A_request_that_breaks_a_rule_names_its_code(string what, string code)
    {
        var request = Break(Request(), what);

        var e = Assert.Throws<SandboxProblemException>(() => SiteRequestRules.Check(request, new SandboxSettings()));
        Assert.Equal("sandbox." + code, e.Error.Code);
    }

    [Fact]
    public void A_refusal_never_echoes_an_env_value_or_a_header_value()
    {
        var request = Request() with
        {
            Env = new Dictionary<string, string> { ["NODE_OPTIONS"] = "planted-env-value" },
        };
        var e = Assert.Throws<SandboxProblemException>(() => SiteRequestRules.Check(request, new SandboxSettings()));
        Assert.DoesNotContain("planted-env-value", e.Message, StringComparison.Ordinal);

        request = Request() with { Request = Request().Request with { Headers = [new SandboxHeader("X-A", "planted\r\nheader")] } };
        e = Assert.Throws<SandboxProblemException>(() => SiteRequestRules.Check(request, new SandboxSettings()));
        Assert.DoesNotContain("planted", e.Message, StringComparison.Ordinal);
    }

    private static SandboxSiteRequest Break(SandboxSiteRequest r, string what) => what switch
    {
        "no request" => r with { Request = null! },
        "project" => r with { ProjectId = "usr_01m9k3hhx7e17rphgf4gyakzxx" },
        "image" => r with { ImageId = "orvano-sb-img/main/x:y" },
        "key function" => r with { Key = "dep_1" },
        "key environment" => r with { Key = "sdp_01m9k3hhx7e17rphgf4gyakzxx:staging" },
        "method connect" => r with { Request = r.Request with { Method = "CONNECT" } },
        "method trace" => r with { Request = r.Request with { Method = "TRACE" } },
        "method space" => r with { Request = r.Request with { Method = "GE T" } },
        "path relative" => r with { Request = r.Request with { Path = "x" } },
        "path space" => r with { Request = r.Request with { Path = "/a b" } },
        "path control" => r with { Request = r.Request with { Path = "/a\u007fb" } },
        "query space" => r with { Request = r.Request with { Query = "a=1 2" } },
        "target long" => r with { Request = r.Request with { Path = "/" + new string('a', 4096), Query = new string('b', 4096) } },
        "host empty" => r with { Request = r.Request with { Host = "" } },
        "host slash" => r with { Request = r.Request with { Host = "shop.sites.example.com/x" } },
        "host userinfo" => r with { Request = r.Request with { Host = "me@shop.sites.example.com" } },
        "host long" => r with { Request = r.Request with { Host = new string('h', 256) } },
        "header name" => Header(r, "Bad Name", "1"),
        "header newline" => Header(r, "X-A", "1\r\nX-B: 2"),
        "header host" => Header(r, "Host", "evil.example.com"),
        "header content length" => Header(r, "Content-Length", "5"),
        "header transfer encoding" => Header(r, "transfer-encoding", "chunked"),
        "header connection" => Header(r, "Connection", "close"),
        "header proxy" => Header(r, "Proxy-Authorization", "Basic x"),
        "header sandbox call" => Header(r, "orvano-sandbox-call", new string('a', 32)),
        "headers many" => r with { Request = r.Request with { Headers = Enumerable.Range(0, 101).Select(i => new SandboxHeader($"X-{i}", "1")).ToList() } },
        "env name" => r with { Env = new Dictionary<string, string> { ["1BAD"] = "x" } },
        "env nul" => r with { Env = new Dictionary<string, string> { ["GOOD"] = "a\0b" } },
        "env port" => r with { Env = new Dictionary<string, string> { ["PORT"] = "80" } },
        "env node options" => r with { Env = new Dictionary<string, string> { ["NODE_OPTIONS"] = "--require /tmp/x.js" } },
        "env hostname" => r with { Env = new Dictionary<string, string> { ["HOSTNAME"] = "0.0.0.0" } },
        "env orvano" => r with { Env = new Dictionary<string, string> { ["ORVANO_OTHER"] = "x" } },
        "env many" => r with { Env = Enumerable.Range(0, 201).ToDictionary(i => $"V{i}", _ => "1") },
        "memory low" => r with { Limits = r.Limits with { MemoryMb = 63 } },
        "memory high" => r with { Limits = r.Limits with { MemoryMb = 2049 } },
        "cpus nan" => r with { Limits = r.Limits with { Cpus = double.NaN } },
        "timeout low" => r with { Limits = r.Limits with { TimeoutMs = 999 } },
        "timeout high" => r with { Limits = r.Limits with { TimeoutMs = 300_001, MaxDurationMs = 300_001 } },
        "duration below timeout" => r with { Limits = r.Limits with { MaxDurationMs = 29_999 } },
        "duration high" => r with { Limits = r.Limits with { MaxDurationMs = 3_600_001 } },
        "instances zero" => r with { Limits = r.Limits with { Instances = 0 } },
        "instances high" => r with { Limits = r.Limits with { Instances = 11 } },
        "per instance zero" => r with { Limits = r.Limits with { RequestsPerInstance = 0 } },
        "per instance high" => r with { Limits = r.Limits with { RequestsPerInstance = 257 } },
        "body negative" => r with { Limits = r.Limits with { MaxBodyBytes = -1 } },
        "body high" => r with { Limits = r.Limits with { MaxBodyBytes = (100L * 1024 * 1024) + 1 } },
        _ => throw new ArgumentOutOfRangeException(nameof(what)),
    };

    private static SandboxSiteRequest Header(SandboxSiteRequest r, string name, string value) =>
        r with { Request = r.Request with { Headers = [new SandboxHeader(name, value)] } };

    private static SandboxSiteRequest Request() => new(
        "prj_01m9k3hhx7e17rphgf4gyakzxx",
        "sha256:" + new string('a', 64),
        "sdp_01m9k3hhx7e17rphgf4gyakzxx:production",
        new SandboxSiteLimits(512, 1, 30_000, 300_000, 3, 32, 10L * 1024 * 1024),
        new Dictionary<string, string> { ["API_URL"] = "https://api.example.com" },
        new SandboxSiteHttp("GET", "/products/7", "q=1", "shop.sites.example.com", [new SandboxHeader("Accept", "text/html")]));
}
