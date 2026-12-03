namespace Orvano.Wire.Events;

// The audit log events of spec 0014 ("Events").

/// <summary>The payload of the <c>audit_log.trimmed</c> event.</summary>
/// <param name="Removed">How many audit events this trim transaction removed.</param>
/// <param name="Cutoff">The cutoff: rows older than this were removed (never one younger than 90 days).</param>
public sealed record AuditLogTrimmed(int Removed, DateTimeOffset Cutoff)
{
    /// <summary>The event type and audit action: <c>audit_log.trimmed</c>.</summary>
    public const string EventType = "audit_log.trimmed";

    /// <summary>The event's definition, registered by <c>AddOrvanoAudit</c>.</summary>
    public static EventDefinition<AuditLogTrimmed> Definition { get; } = new(
        EventType,
        "Old audit events were removed",
        "Written each time the retention trim removes audit events older than the configured retention.",
        OrvanoJsonContext.Default.AuditLogTrimmed);
}
