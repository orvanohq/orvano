using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The row ID of an agent token. Never the secret, which starts with <c>ora_</c>. Renders as <c>agt_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<AgentTokenId>))]
public readonly record struct AgentTokenId : IOrvanoId<AgentTokenId>
{
    private AgentTokenId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "agt";

    /// <inheritdoc />
    public static string Kind => "agent token";

    /// <inheritdoc />
    public static string KindWithArticle => "an agent token";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static AgentTokenId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static AgentTokenId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static AgentTokenId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<AgentTokenId>(s);

    /// <inheritdoc />
    public static AgentTokenId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<AgentTokenId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out AgentTokenId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out AgentTokenId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>agt_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
