using Orvano.Wire.Errors;

namespace Orvano.Modules.Realtime.Inspector;

/// <summary>The live event inspector's own codes (spec 0050, "API surface").</summary>
internal static class InspectorErrors
{
    private const string Docs = "/docs/realtime/console/";

    public static readonly ErrorDefinition CursorInvalid = new("realtime.inspector_cursor_invalid", 400, "Inspector cursor not valid",
        "The cursor is not one this server issued for this project and this account: it is cut, changed, from another project or another account.",
        "Start the inspector again with realtime_inspector.open and read with the cursor it answers, then with the cursor each read answers.",
        Docs);

    public static readonly ErrorDefinition Expired = new("realtime.inspector_expired", 410, "Inspector session ended",
        "The inspector session this cursor belongs to started more than Realtime:InspectorLifetime ago (1 hour by default).",
        "Start the inspector again with realtime_inspector.open. Every start writes an audit row.",
        Docs);

    public static readonly ErrorDefinition Busy = new("realtime.inspector_busy", 503, "Inspector busy",
        "Too many inspector reads are running on this server (Realtime:MaxConcurrentInspectorReads, 4 by default, and one per account at a time), or the log read took longer than Realtime:InspectorReadTimeout.",
        "Wait Retry-After seconds and read again with the same cursor. Keep one inspector open per account.",
        Docs);

    public static IReadOnlyList<ErrorDefinition> All { get; } = [CursorInvalid, Expired, Busy];
}
