using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Audit;

/// <summary>The audit log's error codes (spec 0014, "Errors").</summary>
internal static class AuditErrors
{
    private const string Docs = "/docs/start/audit-log/";

    public static readonly ErrorDefinition NotFound = new("audit_event.not_found", 404, "Audit event not found",
        "No audit event has this ID.",
        "Check the ID. An old event may have been trimmed if a retention time is set.",
        Docs);

    public static readonly ErrorDefinition QueryTimeout = new("audit_event.query_timeout", 503, "The audit query took too long",
        "The audit query took too long and was stopped.",
        "Add `occurred_from` and `occurred_until`, or another filter, and try again.",
        Docs);

    public static readonly IReadOnlyList<ErrorDefinition> All = [NotFound, QueryTimeout];
}
