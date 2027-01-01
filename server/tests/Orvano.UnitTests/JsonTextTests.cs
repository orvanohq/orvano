using System.Text.Json;
using Orvano.Wire.Json;

namespace Orvano.UnitTests;

/// <summary>The longest number stored JSON takes: 1,000 digits, its exponent written out (spec 0032, AC-3).</summary>
public sealed class JsonTextTests
{
    [Theory]
    [InlineData("0", true)]
    [InlineData("1e999", true)]
    [InlineData("1e1000", false)]
    [InlineData("0.001e1002", true)]
    [InlineData("0.001e1003", false)]
    [InlineData("1e-999", true)]
    [InlineData("-1e-1000", false)]
    [InlineData("1.7976931348623157e308", true)]
    [InlineData("4.9406564584124654e-324", true)]
    [InlineData("0e5000", true)]
    [InlineData("1e99999999999999999999", false)]
    [InlineData("""{"a":[1,{"b":1e1000}]}""", false)]
    [InlineData("""{"1e1000":"1e1000"}""", true)]
    public void A_number_fits_up_to_a_thousand_digits(string json, bool fits)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(fits, JsonText.NumbersFit(document.RootElement));
    }

    [Fact]
    public void Digits_before_and_after_the_point_count_together()
    {
        using var most = JsonDocument.Parse(new string('7', 400) + "." + new string('7', 600));
        using var more = JsonDocument.Parse(new string('7', 400) + "." + new string('7', 601));

        Assert.True(JsonText.NumbersFit(most.RootElement));
        Assert.False(JsonText.NumbersFit(more.RootElement));
    }

    [Theory]
    [InlineData("[1e39]", 10, false)] // "1", 39 zeros and two brackets: 42.
    [InlineData("[1e37]", 10, true)]
    [InlineData("[1e38]", 10, false)]
    [InlineData("[-1E-35]", 10, true)] // A sign, a point, 36 digits and two brackets: 40.
    [InlineData("[-1E-36]", 10, false)]
    [InlineData("[1e12,1e12,1e9]", 10, true)]
    [InlineData("[1e12,1e12,1e12]", 10, false)]
    [InlineData("""{"a":{"b":[1e30]}}""", 10, false)]
    [InlineData("[1e131071]", 251, true)] // Counts as 1,000 digits; NumbersFit refuses it.
    [InlineData("[1e131071]", 250, false)]
    [InlineData("[1e99999999999999999999]", 250, false)]
    [InlineData("[1.000e0]", 3, true)] // Never counted as less than it was sent.
    [InlineData("[1.000e0]", 2, false)]
    [InlineData("""["1e999","a1e999"]""", 5, true)]
    public void Json_with_its_numbers_written_out_fits_up_to_four_times_its_limit(string json, long limit, bool fits)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(fits, JsonText.WrittenFits(document.RootElement, limit));
    }
}
