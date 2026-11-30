using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Orvano.Wire;
using Orvano.Wire.Json;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>The HTTP JSON options every endpoint reads and writes with (spec 0006, "JSON rules").</summary>
internal static class HttpJsonRules
{
    public static void Apply(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        options.DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower;
        options.PropertyNameCaseInsensitive = false;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        options.RespectNullableAnnotations = true;
        options.RespectRequiredConstructorParameters = true;
        options.NumberHandling = JsonNumberHandling.Strict;
        options.AllowTrailingCommas = false;
        options.ReadCommentHandling = JsonCommentHandling.Disallow;

        options.Converters.Add(new UtcTimestampConverter());
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false));
        options.Converters.Add(new OptionalJsonConverterFactory());

        // The server may use reflection; Orvano.Wire may not. Wire types come from the source generated context.
        var reflection = new DefaultJsonTypeInfoResolver();
        reflection.Modifiers.Add(Optional.RefuseNullForNonNullable);
        options.TypeInfoResolverChain.Clear();
        options.TypeInfoResolverChain.Add(OrvanoJsonContext.Default);
        options.TypeInfoResolverChain.Add(reflection);
    }
}
