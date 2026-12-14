using System.Reflection;
using Microsoft.AspNetCore.Http;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Audit;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Audit;

/// <summary>
/// The filters of <c>GET /v1/agent_activity</c> (spec 0080, AC-5). Like <see cref="AuditFilters"/>, it binds itself from
/// the raw query string and throws one <c>request.validation_failed</c> with every field error. A parameter it does not
/// name is ignored.
/// </summary>
internal sealed class AgentActivityFilters
{
    public const string AgentTokenIdName = "agent_token_id";
    public const string ViaName = "via";

    /// <summary>Every filter's name, in the order the field errors are listed.</summary>
    public static readonly IReadOnlyList<string> Names =
        [AgentTokenIdName, ViaName, AuditFilters.OccurredFromName, AuditFilters.OccurredUntilName];

    public AgentTokenId? AgentTokenId { get; private init; }

    /// <summary><c>mcp</c>, <c>api</c> or <see langword="null"/> for both.</summary>
    public string? Via { get; private init; }

    public DateTimeOffset? OccurredFrom { get; private init; }

    public DateTimeOffset? OccurredUntil { get; private init; }

    /// <summary>The names of the filters that were sent, for a log line that never holds their values.</summary>
    public IReadOnlyList<string> SetNames { get; private init; } = [];

    /// <summary>Binds from the query string. Throws <see cref="ApiException"/> with every field error at once.</summary>
    public static ValueTask<AgentActivityFilters?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult<AgentActivityFilters?>(Parse(context.Request.Query));
    }

    internal static AgentActivityFilters Parse(IQueryCollection query)
    {
        var errors = new List<FieldError>();
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Names)
        {
            if (!query.TryGetValue(name, out var values))
            {
                continue;
            }

            if (values.Count != 1)
            {
                errors.Add(AuditFilters.Error(name, "invalid", $"{name} may be sent only once."));
                continue;
            }

            raw[name] = values[0] ?? "";
        }

        AgentTokenId? token = null;
        if (raw.TryGetValue(AgentTokenIdName, out var tokenText))
        {
            if (OrvanoId.TryParse<AgentTokenId>(tokenText, out var parsed, out var problem))
            {
                token = parsed;
            }
            else
            {
                errors.Add(AuditFilters.IdError(AgentTokenIdName, problem, "an agent token ID (agt_...)"));
            }
        }

        string? via = null;
        if (raw.TryGetValue(ViaName, out var viaText))
        {
            if (AgentActivityVia.All.Contains(viaText, StringComparer.Ordinal))
            {
                via = viaText;
            }
            else
            {
                errors.Add(AuditFilters.Error(ViaName, "invalid_value", $"via is one of {string.Join(", ", AgentActivityVia.All)}."));
            }
        }

        var from = AuditFilters.Time(raw, AuditFilters.OccurredFromName, errors);
        var until = AuditFilters.Time(raw, AuditFilters.OccurredUntilName, errors);
        if (from is { } start && until is { } end && end <= start)
        {
            errors.Add(AuditFilters.Error(AuditFilters.OccurredUntilName, "invalid_value", "occurred_until must be later than occurred_from."));
            until = null;
        }

        if (errors.Count > 0)
        {
            var ordered = errors.OrderBy(e => IndexOf(e.Field)).ToList();
            throw new ApiException(PlatformErrors.ValidationFailed, "One or more filters are not valid. Every failure is in errors.", errors: ordered);
        }

        return new AgentActivityFilters
        {
            AgentTokenId = token,
            Via = via,
            OccurredFrom = from,
            OccurredUntil = until,
            SetNames = [.. Names.Where(raw.ContainsKey)],
        };
    }

    private static int IndexOf(string field)
    {
        for (var i = 0; i < Names.Count; i++)
        {
            if (Names[i] == field)
            {
                return i;
            }
        }

        return Names.Count;
    }
}
