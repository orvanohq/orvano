using System.Net;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>How the executor passes a function's answer headers on (spec 0062, AC-6; spec 0083, AC-10).</summary>
public sealed class AnswerHeadersTests
{
    [Fact]
    public void Repeated_set_cookie_values_stay_apart_one_per_line_and_other_headers_join_with_a_comma()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        response.Headers.TryAddWithoutValidation("Set-Cookie", "a=1; Expires=Wed, 21 Oct 2026 07:28:00 GMT");
        response.Headers.TryAddWithoutValidation("Set-Cookie", "b=2; HttpOnly");
        response.Headers.TryAddWithoutValidation("X-Thing", "one");
        response.Headers.TryAddWithoutValidation("X-Thing", "two");

        var headers = RunInvoker.AnswerHeaders(response)!;

        Assert.Equal("a=1; Expires=Wed, 21 Oct 2026 07:28:00 GMT\nb=2; HttpOnly", headers["Set-Cookie"]);
        Assert.Equal("one, two", headers["X-Thing"]);
    }
}
