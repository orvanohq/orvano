using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>One cron schedule that adds jobs (spec 0008). Renders as <c>sch_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<ScheduleId>))]
public readonly record struct ScheduleId : IOrvanoId<ScheduleId>
{
    private ScheduleId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "sch";

    /// <inheritdoc />
    public static string Kind => "schedule";

    /// <inheritdoc />
    public static string KindWithArticle => "a schedule";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static ScheduleId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static ScheduleId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static ScheduleId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<ScheduleId>(s);

    /// <inheritdoc />
    public static ScheduleId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<ScheduleId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out ScheduleId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out ScheduleId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>sch_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
