using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Redacts every log record before any exporter sees it (spec 0093, AC-12). The host's redactor runs over the formatted
/// message, the body and every attribute that is not a number or a boolean; an attached exception becomes its type name
/// and stack trace, never its message. The OpenTelemetry logger runs without scopes, so the record takes
/// <c>request_id</c>, <c>project_id</c> and <c>mcp_tool</c> from the nearest span that carries them instead. Pattern
/// based: a raw value with no pattern is not caught, so log templates still name typed values only.
/// </summary>
public sealed class LogScrubber(Func<string, string> redact) : BaseProcessor<LogRecord>
{
    /// <summary>The span tags a record copies, each with the attribute name it gets.</summary>
    private static readonly (string Tag, string Attribute)[] Ids =
    [
        ("orvano.request_id", "request_id"),
        ("orvano.project_id", "project_id"),
        ("orvano.mcp.tool", "mcp_tool"),
    ];

    /// <inheritdoc />
    public override void OnEnd(LogRecord data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.FormattedMessage is { } message)
        {
            data.FormattedMessage = redact(message);
        }

        if (data.Body is { } body)
        {
            data.Body = redact(body);
        }

        var attributes = new List<KeyValuePair<string, object?>>((data.Attributes?.Count ?? 0) + 5);
        if (data.Attributes is { } existing)
        {
            foreach (var (key, value) in existing)
            {
                attributes.Add(new(key, Clean(value)));
            }
        }

        if (data.Exception is { } exception)
        {
            attributes.Add(new("exception.type", exception.GetType().FullName));
            if (exception.StackTrace is { } stackTrace)
            {
                attributes.Add(new("exception.stacktrace", redact(stackTrace)));
            }

            data.Exception = null;
        }

        foreach (var (tag, attribute) in Ids)
        {
            if (Nearest(tag) is { } value)
            {
                attributes.Add(new(attribute, value));
            }
        }

        data.Attributes = attributes;
    }

    // Numbers and booleans pass as they are; everything else is text to redact.
    private object? Clean(object? value) => value switch
    {
        null => null,
        bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => value,
        string text => redact(text),
        _ => redact(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty),
    };

    private static string? Nearest(string tag)
    {
        for (var activity = Activity.Current; activity is not null; activity = activity.Parent)
        {
            if (activity.GetTagItem(tag) is string value)
            {
                return value;
            }
        }

        return null;
    }
}
