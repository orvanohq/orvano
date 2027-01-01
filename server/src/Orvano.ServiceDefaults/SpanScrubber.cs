using System.Collections.Frozen;
using System.Diagnostics;
using OpenTelemetry;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Keeps only typed, allowlisted attributes on every finished span before any exporter sees it (spec 0093, AC-10):
/// no path, query, header, host or address a caller sent, and no text a library might add later. A client span keeps
/// the server it called, with <c>url.full</c> cut to its origin. The status description is cleared. A span that carries
/// an event (an exception event holds its message) is marked not recorded, so no exporter sends it; neither
/// instrumentation records exceptions, so none should.
/// </summary>
public sealed class SpanScrubber : BaseProcessor<Activity>
{
    /// <summary>The attributes every span may keep. Adding one is a spec change.</summary>
    public static readonly FrozenSet<string> Kept = FrozenSet.Create(StringComparer.Ordinal,
        "http.request.method",
        "http.response.status_code",
        "http.route",
        "url.scheme",
        "network.protocol.name",
        "network.protocol.version",
        "error.type",
        "orvano.request_id",
        "orvano.project_id",
        "orvano.operation",
        "orvano.mcp.tool");

    /// <summary>The attributes a client span may also keep: the server it called.</summary>
    public static readonly FrozenSet<string> ClientKept = FrozenSet.Create(StringComparer.Ordinal, "server.address", "server.port");

    private const string UrlFull = "url.full";

    /// <inheritdoc />
    public override void OnEnd(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Scrub(data);
    }

    /// <summary>Applies the allowlist to one span. Public for the unit tests.</summary>
    public static void Scrub(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        var client = activity.Kind == ActivityKind.Client;
        string? origin = null;
        List<string>? dropped = null;
        foreach (var (key, value) in activity.TagObjects)
        {
            if (Kept.Contains(key) || (client && ClientKept.Contains(key)))
            {
                continue;
            }

            if (client && key == UrlFull)
            {
                origin = Origin(value);
            }

            (dropped ??= []).Add(key);
        }

        if (dropped is not null)
        {
            foreach (var key in dropped)
            {
                // SetTag with null removes one tag of that name; a library may have added it twice.
                while (activity.GetTagItem(key) is not null)
                {
                    activity.SetTag(key, null);
                }
            }
        }

        if (origin is not null)
        {
            activity.SetTag(UrlFull, origin);
        }

        if (activity.StatusDescription is not null)
        {
            activity.SetStatus(activity.Status);
        }

        // A caller's tracestate header becomes the server span's trace state: a raw header value, so it never leaves.
        // Empty, not null: with null the getter answers the trace state of a parent span in this process.
        if (activity.TraceStateString is not null)
        {
            activity.TraceStateString = "";
        }

        if (activity.Events.Any())
        {
            activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }

    // The scheme, host and port only: never the user info, path, query or fragment.
    private static string? Origin(object? value)
    {
        var text = value switch
        {
            Uri uri => uri.IsAbsoluteUri ? uri.OriginalString : null,
            string s => s,
            _ => null,
        };
        if (text is null || !Uri.TryCreate(text, UriKind.Absolute, out var parsed) || string.IsNullOrEmpty(parsed.Host))
        {
            return null;
        }

        return $"{parsed.Scheme}://{parsed.IdnHost}:{parsed.Port}";
    }
}
