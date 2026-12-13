using System.Diagnostics.Metrics;

namespace Orvano.Modules.Ai;

/// <summary>The instruments on the <c>Orvano.Ai</c> meter (spec 0033, "Observability"). Dry runs are never counted.</summary>
internal sealed class AiMetrics
{
    public const string MeterName = "Orvano.Ai";

    private readonly Counter<long> _created;
    private readonly Counter<long> _revoked;
    private readonly Counter<long> _rejected;

    private readonly Counter<long> _approvalsRequested;
    private readonly Counter<long> _approvalsDecided;
    private readonly Counter<long> _approvalsVoided;

    private readonly Counter<long> _oauthRegistrations;
    private readonly Counter<long> _oauthFetches;
    private readonly Counter<long> _oauthAuthorizations;
    private readonly Counter<long> _oauthTokens;

    private readonly Counter<long> _toolCalls;
    private readonly Histogram<double> _toolDuration;

    public AiMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _toolCalls = meter.CreateCounter<long>("orvano.ai.mcp.tool_calls", description: "MCP tool calls, by tool and outcome: ok, refused or error (spec 0035).");
        _toolDuration = meter.CreateHistogram<double>("orvano.ai.mcp.tool_duration", unit: "ms", description: "How long MCP tool calls take, by tool.");
        _created = meter.CreateCounter<long>("orvano.ai.agent_tokens.created", description: "Agent tokens issued.");
        _revoked = meter.CreateCounter<long>("orvano.ai.agent_tokens.revoked", description: "Agent tokens revoked, by reason.");
        _approvalsRequested = meter.CreateCounter<long>("orvano.ai.approvals.requested", description: "Approvals agents asked for, by kind (spec 0061, 0067).");
        _approvalsDecided = meter.CreateCounter<long>("orvano.ai.approvals.decided", description: "Approvals decided, by kind and decision: approved, rejected or voided.");
        _approvalsVoided = meter.CreateCounter<long>("orvano.ai.approvals.voided", description: "Approvals voided, by kind and reason.");
        _oauthRegistrations = meter.CreateCounter<long>("orvano.ai.oauth.registrations", description: "OAuth client registrations, by outcome: created, invalid or limited (spec 0063).");
        _oauthFetches = meter.CreateCounter<long>("orvano.ai.oauth.metadata_fetches", description: "Client metadata document reads, by outcome: fetched, cached or failed.");
        _oauthAuthorizations = meter.CreateCounter<long>("orvano.ai.oauth.authorizations", description: "OAuth sign ins, by outcome: started, refused, approved or denied.");
        _oauthTokens = meter.CreateCounter<long>("orvano.ai.oauth.tokens", description: "OAuth code exchanges, by outcome: issued, invalid_client, invalid_grant, reused or limited.");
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

    /// <summary>One tool call: <paramref name="tool"/> is a known tool name or <c>unknown</c>, never a raw client string.</summary>
    public void ToolCalled(string tool, string outcome, TimeSpan elapsed)
    {
        var toolTag = new KeyValuePair<string, object?>("tool", tool);
        _toolCalls.Add(1, toolTag, new KeyValuePair<string, object?>("outcome", outcome));
        _toolDuration.Record(elapsed.TotalMilliseconds, toolTag);
    }

    public void ApprovalRequested(string kind) => _approvalsRequested.Add(1, Kind(kind));

    public void ApprovalDecided(string kind, string decision) =>
        _approvalsDecided.Add(1, Kind(kind), new KeyValuePair<string, object?>("decision", decision));

    public void ApprovalVoided(string kind, string reason)
    {
        _approvalsDecided.Add(1, Kind(kind), new KeyValuePair<string, object?>("decision", "voided"));
        _approvalsVoided.Add(1, Kind(kind), new KeyValuePair<string, object?>("reason", reason));
    }

    // Spec 0067: the approval kind, migration, bucket_delete or function_delete.
    private static KeyValuePair<string, object?> Kind(string kind) => new("kind", kind);

    public void OAuthRegistration(string outcome) => _oauthRegistrations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void OAuthMetadataFetch(string outcome) => _oauthFetches.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void OAuthAuthorization(string outcome) => _oauthAuthorizations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void OAuthToken(string outcome) => _oauthTokens.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Rejected(string reason) => _rejected.Add(1, new KeyValuePair<string, object?>("reason", reason));
}
