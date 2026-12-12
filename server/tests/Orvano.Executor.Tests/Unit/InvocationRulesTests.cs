using Orvano.Executor.Api;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>The invocation input rules (spec 0053, AC-6).</summary>
public sealed class InvocationRulesTests
{
    [Fact]
    public void A_good_request_passes() => InvocationRules.Check(Request(), new SandboxSettings());

    public static TheoryData<string, string> Bad => new()
    {
        { "project", "invalid_request" },
        { "image", "invalid_request" },
        { "key empty", "invalid_request" },
        { "key long", "invalid_request" },
        { "key space", "invalid_request" },
        { "method lower", "invalid_request" },
        { "path relative", "invalid_request" },
        { "path space", "invalid_request" },
        { "path backslash", "invalid_request" },
        { "path hash", "invalid_request" },
        { "path long bytes", "invalid_request" },
        { "query hash", "invalid_request" },
        { "header name", "invalid_request" },
        { "header newline", "invalid_request" },
        { "headers many", "invalid_request" },
        { "header sandbox call", "invalid_request" },
        { "env name", "invalid_request" },
        { "env reserved", "invalid_request" },
        { "env proxy lower", "invalid_request" },
        { "env sandbox prefix", "invalid_request" },
        { "env many", "invalid_request" },
        { "memory low", "limit_out_of_range" },
        { "memory high", "limit_out_of_range" },
        { "cpus nan", "limit_out_of_range" },
        { "cpus high", "limit_out_of_range" },
        { "timeout low", "limit_out_of_range" },
        { "timeout high", "limit_out_of_range" },
        { "concurrency zero", "limit_out_of_range" },
        { "concurrency high", "limit_out_of_range" },
        { "body large", "body_too_large" },
    };

    [Theory]
    [MemberData(nameof(Bad))]
    public void A_request_that_breaks_a_rule_names_its_code(string what, string code)
    {
        var request = Break(Request(), what);

        var e = Assert.Throws<SandboxProblemException>(() => InvocationRules.Check(request, new SandboxSettings()));
        Assert.Equal("sandbox." + code, e.Error.Code);
    }

    private static SandboxInvocationRequest Break(SandboxInvocationRequest r, string what) => what switch
    {
        "project" => r with { ProjectId = "usr_01m9k3hhx7e17rphgf4gyakzxx" },
        "image" => r with { ImageId = "orvano-sb-img/main/x:y" },
        "key empty" => r with { Key = "" },
        "key long" => r with { Key = new string('k', 129) },
        "key space" => r with { Key = "a b" },
        "method lower" => r with { Request = r.Request with { Method = "get" } },
        "path relative" => r with { Request = r.Request with { Path = "x" } },
        "path space" => r with { Request = r.Request with { Path = "/a b" } },
        "path backslash" => r with { Request = r.Request with { Path = "/a\\b" } },
        "path hash" => r with { Request = r.Request with { Path = "/a#b" } },
        "path long bytes" => r with { Request = r.Request with { Path = "/" + new string('é', 1024) } },
        "query hash" => r with { Request = r.Request with { Query = "a=1#x" } },
        "header name" => r with { Request = r.Request with { Headers = new Dictionary<string, string> { ["Bad Name"] = "1" } } },
        "header newline" => r with { Request = r.Request with { Headers = new Dictionary<string, string> { ["X-A"] = "1\r\nX-B: 2" } } },
        "header sandbox call" => r with { Request = r.Request with { Headers = new Dictionary<string, string> { ["orvano-sandbox-call"] = new string('a', 32) } } },
        "headers many" => r with { Request = r.Request with { Headers = Enumerable.Range(0, 101).ToDictionary(i => $"X-{i}", _ => "1") } },
        "env name" => r with { Env = new Dictionary<string, string> { ["1BAD"] = "x" } },
        "env reserved" => r with { Env = new Dictionary<string, string> { ["PATH"] = "/evil" } },
        "env proxy lower" => r with { Env = new Dictionary<string, string> { ["https_proxy"] = "" } },
        "env sandbox prefix" => r with { Env = new Dictionary<string, string> { ["ORVANO_SANDBOX_X"] = "1" } },
        "env many" => r with { Env = Enumerable.Range(0, 101).ToDictionary(i => $"V{i}", _ => "1") },
        "memory low" => r with { Limits = r.Limits with { MemoryMb = 63 } },
        "memory high" => r with { Limits = r.Limits with { MemoryMb = 2049 } },
        "cpus nan" => r with { Limits = r.Limits with { Cpus = double.NaN } },
        "cpus high" => r with { Limits = r.Limits with { Cpus = 2.5 } },
        "timeout low" => r with { Limits = r.Limits with { TimeoutMs = 999 } },
        "timeout high" => r with { Limits = r.Limits with { TimeoutMs = 300_001 } },
        "concurrency zero" => r with { Limits = r.Limits with { Concurrency = 0 } },
        "concurrency high" => r with { Limits = r.Limits with { Concurrency = 11 } },
        "body large" => r with { Request = r.Request with { BodyBase64 = Convert.ToBase64String(new byte[(6 * 1024 * 1024) + 1]) } },
        _ => throw new ArgumentOutOfRangeException(nameof(what)),
    };

    private static SandboxInvocationRequest Request() => new(
        "prj_01m9k3hhx7e17rphgf4gyakzxx",
        "sha256:" + new string('a', 64),
        "dep_1",
        new SandboxLimits(128, 0.5, 5000, 1),
        new Dictionary<string, string> { ["API_KEY"] = "k" },
        new SandboxHttpRequest("POST", "/hook", "a=1", new Dictionary<string, string> { ["X-Test"] = "1" }, "aGk="));
}
