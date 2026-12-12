using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Functions;

// The public shapes of spec 0062 a direct call answers with, shared by orvano and the CLI.

/// <summary>How a call's body is written in JSON (spec 0062, AC-9).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FunctionBodyEncoding>))]
public enum FunctionBodyEncoding
{
    /// <summary>The bytes as UTF-8 text.</summary>
    [JsonStringEnumMemberName("utf8")]
    Utf8,

    /// <summary>The bytes in base64.</summary>
    [JsonStringEnumMemberName("base64")]
    Base64,
}

/// <summary>The answer of <c>function.invoke</c> (spec 0062, AC-9): the function's own answer, filtered as on <c>/fn</c>.</summary>
/// <param name="RunId">The call's run (<c>run_</c>); null on a dry run.</param>
/// <param name="Status">The function's status code; null on a dry run.</param>
/// <param name="Headers">The function's answer headers that pass the filter, a repeated header joined with <c>, </c>; null on a dry run.</param>
/// <param name="Body">The function's answer body, in <paramref name="BodyEncoding"/>; null on a dry run.</param>
/// <param name="BodyEncoding"><c>utf8</c> when the body is valid UTF-8, else <c>base64</c>.</param>
/// <param name="DurationMs">How long the call took in the executor, in milliseconds.</param>
/// <param name="ColdStart">Whether the call started a new container.</param>
public sealed record FunctionCallResult(
    RunId? RunId,
    int? Status,
    IReadOnlyDictionary<string, string>? Headers,
    string? Body,
    FunctionBodyEncoding BodyEncoding,
    long DurationMs,
    bool ColdStart);
