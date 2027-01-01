using System.Text.Json;
using Orvano.Wire.Json;

namespace Orvano.UnitTests;

/// <summary>What a timestamp in a request body may look like (spec 0006): ISO 8601 with a zone, and nothing else.</summary>
public sealed class UtcTimestampConverterTests
{
    private static readonly JsonSerializerOptions Options = new() { Converters = { new UtcTimestampConverter() } };

    [Theory]
    [InlineData("October-01-2026")]
    [InlineData("01-October-2026")]
    [InlineData("August 1 2026 10:00 Z")]
    [InlineData("Thu, 01 Oct 2026 10:00:00 GMT")]
    [InlineData("2026-10-01")]
    [InlineData("2026-10-01T10:00:00")]
    [InlineData("2026-13-01T10:00:00Z")]
    [InlineData("2026-10-01T10:00:00Z\n")]
    [InlineData("")]
    public void Text_that_is_not_iso_8601_with_a_zone_is_refused(string text) =>
        Assert.Throws<JsonException>(() => Read(text));

    [Theory]
    [InlineData("2026-10-01T10:00:00Z")]
    [InlineData("2026-10-01t10:00:00z")]
    [InlineData("2026-10-01T10:00Z")]
    [InlineData("2026-10-01T10:00:00.000000Z")]
    [InlineData("2026-10-01T12:00:00+02:00")]
    [InlineData("2026-10-01T12:00:00.0+0200")]
    [InlineData("2026-10-01T12:00:00+02")]
    [InlineData("2026-10-01T06:30:00-03:30")]
    public void Iso_8601_with_a_zone_is_read_as_utc(string text)
    {
        var value = Read(text);

        Assert.Equal(new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero), value);
        Assert.Equal(TimeSpan.Zero, value.Offset);
    }

    private static DateTimeOffset Read(string text) => JsonSerializer.Deserialize<DateTimeOffset>(JsonSerializer.Serialize(text), Options);
}
