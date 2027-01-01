using System.Text;
using System.Text.Json;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Errors;

namespace Orvano.UnitTests;

/// <summary>Spec 0006, "JSON body failures": a bad value inside an <see cref="Optional{T}"/> names its whole path, as it would in a plain field.</summary>
public sealed class OptionalFieldTests
{
    [Theory]
    [InlineData("""{"values":["SECRET",5]}""", "values[1]")]
    [InlineData("""{"values":"SECRET"}""", "values")]
    [InlineData("""{"group":{"max":"SECRET"}}""", "group.max")]
    [InlineData("""{"group":{"inner":["a",true]}}""", "group.inner[1]")]
    [InlineData("""{"group":{"max":1,"items":[{"size":1},{"size":"SECRET"}]}}""", "group.items[1].size")]
    [InlineData("""{"plain":{"inner":[1]}}""", "plain.inner[0]")]
    [InlineData("""{"group":7}""", "group")]
    public void A_bad_value_names_its_whole_path(string json, string field)
    {
        var options = new JsonSerializerOptions();
        HttpJsonRules.Apply(options);
        var exception = Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<Patch>(json, options));

        var error = Assert.Single(JsonBodyFailures.Explain(Encoding.UTF8.GetBytes(json), typeof(Patch), options, exception).Errors!);

        Assert.Equal(new FieldError("body", field, "invalid_type", "This field has the wrong type or may not be null."), error);
        Assert.DoesNotContain("SECRET", exception.Message, StringComparison.Ordinal);
    }

    internal sealed class Patch
    {
        public Optional<IReadOnlyList<string>> Values { get; init; }

        public Optional<Group> Group { get; init; }

        public Group? Plain { get; init; }
    }

    internal sealed class Group
    {
        public Optional<int?> Max { get; init; }

        public Optional<IReadOnlyList<string>> Inner { get; init; }

        public IReadOnlyList<Item>? Items { get; init; }
    }

    internal sealed class Item
    {
        public int Size { get; init; }
    }
}
