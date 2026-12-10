using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Realtime.Dispatch;
using Orvano.Modules.Realtime.Resume;

namespace Orvano.Modules.Realtime.Connections;

/// <summary>The singletons every connection uses, in one bundle.</summary>
internal sealed class ConnectionServices(
    ConnectionRegistry registry,
    IEventLog log,
    IEnumerable<ICredentialCheck> checks,
    ISchemaOverview schemas,
    IBucketReadRules buckets,
    Persistence.RoomRuleStore roomRules,
    IKeyedHash keyedHash,
    EventDelivery delivery,
    ResumeGate resumeGate,
    IOptions<RealtimeOptions> options,
    RealtimeMetrics metrics,
    TimeProvider time,
    ILogger<RealtimeConnection> logger)
{
    private readonly ICredentialCheck[] _checks = [.. checks];

    public ConnectionRegistry Registry { get; } = registry;

    public IEventLog Log { get; } = log;

    public ISchemaOverview Schemas { get; } = schemas;

    public IBucketReadRules Buckets { get; } = buckets;

    public Persistence.RoomRuleStore RoomRules { get; } = roomRules;

    /// <summary>The keyed hash resume cursors are signed and masked with (spec 0046).</summary>
    public IKeyedHash KeyedHash { get; } = keyedHash;

    /// <summary>The matcher live delivery uses, shared with a resume's replay.</summary>
    public EventDelivery Delivery { get; } = delivery;

    /// <summary>The per process replay slots.</summary>
    public ResumeGate ResumeGate { get; } = resumeGate;

    public RealtimeOptions Options => options.Value;

    public RealtimeMetrics Metrics { get; } = metrics;

    public TimeProvider Time { get; } = time;

    public ILogger Logger { get; } = logger;

    /// <summary>The check that owns a credential's kind, or null (a CLI token, or anything unknown).</summary>
    public ICredentialCheck? CheckFor(string credential) => _checks.FirstOrDefault(c => c.Owns(credential));
}
