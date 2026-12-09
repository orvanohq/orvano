using System.Diagnostics.Metrics;

namespace Orvano.Modules.Ai;

/// <summary>The instruments on the <c>Orvano.Ai</c> meter (spec 0033, "Observability"). Dry runs are never counted.</summary>
internal sealed class AiMetrics
{
    public const string MeterName = "Orvano.Ai";

    private readonly Counter<long> _created;
    private readonly Counter<long> _revoked;
    private readonly Counter<long> _rejected;

    public AiMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _created = meter.CreateCounter<long>("orvano.ai.agent_tokens.created", description: "Agent tokens issued.");
        _revoked = meter.CreateCounter<long>("orvano.ai.agent_tokens.revoked", description: "Agent tokens revoked, by reason.");
        _rejected = meter.CreateCounter<long>("orvano.ai.agent_tokens.rejected", description: "Agent tokens refused in Identify, by reason: invalid, revoked, expired, issuer_inactive or limited.");
    }

    public void Created() => _created.Add(1);

    public void Revoked(string reason, int count = 1)
    {
        if (count > 0)
        {
            _revoked.Add(count, new KeyValuePair<string, object?>("reason", reason));
        }
    }

    public void Rejected(string reason) => _rejected.Add(1, new KeyValuePair<string, object?>("reason", reason));
}
