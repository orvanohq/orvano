using System.Text;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Database.Rows;

namespace Orvano.UnitTests;

/// <summary>What a row body may hold before any column is looked at (spec 0032, AC-3).</summary>
public sealed class RowBodyUnitTests
{
    [Theory]
    [InlineData("""{"title":"\ud800"}""")]
    [InlineData("""{"title":"a\udc00b"}""")]
    [InlineData("""{"\ud800":1}""")]
    [InlineData("""{"rows":[{"meta":{"a":["\ud83d"]}}]}""")]
    [InlineData("""{"meta":{"\ud83d\ud83d":1}}""")]
    public void A_broken_unicode_escape_is_bad_json(string body)
    {
        var refused = Assert.Throws<ApiException>(() => RowBody.Parse(Encoding.UTF8.GetBytes(body), 1_048_576));
        Assert.Equal("request.invalid", refused.Definition.Code);
    }

    [Fact]
    public void Bytes_that_are_not_utf8_are_bad_json()
    {
        byte[] body = [.. "{\"title\":\""u8, 0xC3, 0x28, .. "\"}"u8];
        var refused = Assert.Throws<ApiException>(() => RowBody.Parse(body, 1_048_576));
        Assert.Equal("request.invalid", refused.Definition.Code);
    }

    [Theory]
    [InlineData("""{"title":"\ud83d\ude00"}""", "\U0001F600")]
    [InlineData("""{"title":"\\ud800"}""", "\\ud800")]
    [InlineData("""{"title":"\u00e9"}""", "\u00e9")]
    public void A_whole_escape_is_read(string body, string title)
    {
        using var document = RowBody.Parse(Encoding.UTF8.GetBytes(body), 1_048_576);
        Assert.Equal(title, document.RootElement.GetProperty("title").GetString());
    }
}
