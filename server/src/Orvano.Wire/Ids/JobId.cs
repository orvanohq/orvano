using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>One background job in the queue (spec 0008). Renders as <c>job_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<JobId>))]
public readonly record struct JobId : IOrvanoId<JobId>
{
    private JobId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "job";

    /// <inheritdoc />
    public static string Kind => "job";

    /// <inheritdoc />
    public static string KindWithArticle => "a job";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static JobId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static JobId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static JobId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<JobId>(s);

    /// <inheritdoc />
    public static JobId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<JobId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out JobId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out JobId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>job_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
