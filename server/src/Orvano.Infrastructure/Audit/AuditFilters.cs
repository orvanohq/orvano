using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Audit;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Audit;

/// <summary>
/// The filters of <c>GET /v1/audit_events</c> (spec 0014, "Filters"). It binds itself from the raw query string, checks
/// every parameter, and throws one <c>request.validation_failed</c> carrying every field error, so a bad ID answers a
/// field error and never <c>id.invalid</c>. A parameter it does not name is ignored.
/// </summary>
internal sealed partial class AuditFilters
{
    public const string ProjectIdName = "project_id";
    public const string ActorTypeName = "actor_type";
    public const string ActorIdName = "actor_id";
    public const string ActionName = "action";
    public const string TargetTypeName = "target_type";
    public const string TargetIdName = "target_id";
    public const string OccurredFromName = "occurred_from";
    public const string OccurredUntilName = "occurred_until";
    public const string RequestIdName = "request_id";

    public const int MaxTargetIdLength = 255;

    /// <summary>Every filter's name, in the order the field errors are listed.</summary>
    public static readonly IReadOnlyList<string> Names =
        [ProjectIdName, ActorTypeName, ActorIdName, ActionName, TargetTypeName, TargetIdName, OccurredFromName, OccurredUntilName, RequestIdName];

    public ProjectId? ProjectId { get; private init; }

    public AuditActorType? ActorType { get; private init; }

    /// <summary>The actor ID with the actor type its prefix names.</summary>
    public (Guid Id, AuditActorType Type)? Actor { get; private init; }

    /// <summary>An exact action, such as <c>api_key.created</c>.</summary>
    public string? Action { get; private init; }

    /// <summary>An action family's prefix, ending in a dot, such as <c>api_key.</c>.</summary>
    public string? ActionFamily { get; private init; }

    public string? TargetType { get; private init; }

    public string? TargetId { get; private init; }

    public DateTimeOffset? OccurredFrom { get; private init; }

    public DateTimeOffset? OccurredUntil { get; private init; }

    public RequestId? RequestId { get; private init; }

    /// <summary>
    /// Only rows an MCP tool call wrote (<see langword="true"/>) or only rows without one (<see langword="false"/>). Set
    /// only by <see cref="ForAgentActivity"/> (spec 0080): <c>audit_events.list</c> has no such filter.
    /// </summary>
    public bool? ViaMcp { get; private init; }

    /// <summary>The names of the filters that were sent, for a log line that never holds their values.</summary>
    public IReadOnlyList<string> SetNames { get; private init; } = [];

    /// <summary>Binds from the query string. Throws <see cref="ApiException"/> with every field error at once.</summary>
    public static ValueTask<AuditFilters?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult<AuditFilters?>(Parse(context.Request.Query));
    }

    /// <summary>
    /// The filters of <c>agent_token.list_audit_events</c> (spec 0033, AC-17): the events the agent token made in its own
    /// project, and nothing the query string can widen.
    /// </summary>
    internal static AuditFilters ForAgent(AgentTokenId agentTokenId, ProjectId projectId) => new()
    {
        ProjectId = projectId,
        ActorType = AuditActorType.Agent,
        Actor = (agentTokenId.Value, AuditActorType.Agent),
    };

    /// <summary>
    /// The filters of <c>agent_activity.list</c> (spec 0080, AC-5): the agent rows of the caller's project, narrowed by
    /// what <see cref="AgentActivityFilters"/> read from the query string.
    /// </summary>
    internal static AuditFilters ForAgentActivity(ProjectId projectId, AgentActivityFilters filters) => new()
    {
        ProjectId = projectId,
        ActorType = AuditActorType.Agent,
        Actor = filters.AgentTokenId is { } token ? (token.Value, AuditActorType.Agent) : null,
        OccurredFrom = filters.OccurredFrom,
        OccurredUntil = filters.OccurredUntil,
        ViaMcp = filters.Via switch
        {
            AgentActivityVia.Mcp => true,
            AgentActivityVia.Api => false,
            _ => null,
        },
        SetNames = filters.SetNames,
    };

    internal static AuditFilters Parse(IQueryCollection query)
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
                errors.Add(Error(name, "invalid", $"{name} may be sent only once."));
                continue;
            }

            raw[name] = values[0] ?? "";
        }

        ProjectId? projectId = null;
        if (raw.TryGetValue(ProjectIdName, out var projectText))
        {
            if (OrvanoId.TryParse<ProjectId>(projectText, out var parsed, out var problem))
            {
                projectId = parsed;
            }
            else
            {
                errors.Add(IdError(ProjectIdName, problem, "a project ID (prj_...)"));
            }
        }

        AuditActorType? actorType = null;
        if (raw.TryGetValue(ActorTypeName, out var typeText))
        {
            if (AuditActorTypeNames.TryFromName(typeText, out var type))
            {
                actorType = type;
            }
            else
            {
                errors.Add(Error(ActorTypeName, "invalid_value", $"actor_type is one of {string.Join(", ", AuditActorTypeNames.All)}."));
            }
        }

        (Guid, AuditActorType)? actor = null;
        if (raw.TryGetValue(ActorIdName, out var actorText))
        {
            if (ParseActor(actorText) is { } found)
            {
                if (found.Error is { } error)
                {
                    errors.Add(error);
                }
                else if (actorType is { } wanted && wanted != found.Type)
                {
                    errors.Add(Error(ActorIdName, "invalid_value", $"actor_id is {KindOf(found.Type)} ID, which disagrees with actor_type {wanted.ToName()}."));
                }
                else
                {
                    actor = (found.Id, found.Type);
                }
            }
        }

        string? action = null;
        string? family = null;
        if (raw.TryGetValue(ActionName, out var actionText))
        {
            if (ExactAction().IsMatch(actionText))
            {
                action = actionText;
            }
            else if (FamilyAction().IsMatch(actionText))
            {
                family = actionText[..^1];
            }
            else
            {
                errors.Add(Error(ActionName, "invalid_format", "action is one action, such as api_key.created, or a family ending in .*, such as api_key.*."));
            }
        }

        string? targetType = null;
        if (raw.TryGetValue(TargetTypeName, out var targetTypeText))
        {
            if (TargetTypePattern().IsMatch(targetTypeText))
            {
                targetType = targetTypeText;
            }
            else
            {
                errors.Add(Error(TargetTypeName, "invalid_format", "target_type is 1 to 63 lowercase letters, digits or underscores, starting with a letter, such as api_key."));
            }
        }

        string? targetId = null;
        if (raw.TryGetValue(TargetIdName, out var targetIdText))
        {
            if (targetIdText.Length == 0)
            {
                errors.Add(Error(TargetIdName, "invalid_format", "target_id must not be empty."));
            }
            else if (targetIdText.Length > MaxTargetIdLength)
            {
                errors.Add(Error(TargetIdName, "too_long", $"target_id is at most {MaxTargetIdLength} characters."));
            }
            else
            {
                targetId = targetIdText;
            }

            if (!raw.ContainsKey(TargetTypeName) && !errors.Exists(e => e.Field == TargetTypeName))
            {
                errors.Add(Error(TargetTypeName, "required", "target_type is required when target_id is sent."));
            }
        }

        var from = Time(raw, OccurredFromName, errors);
        var until = Time(raw, OccurredUntilName, errors);
        if (from is { } start && until is { } end && end <= start)
        {
            errors.Add(Error(OccurredUntilName, "invalid_value", "occurred_until must be later than occurred_from."));
            until = null;
        }

        RequestId? requestId = null;
        if (raw.TryGetValue(RequestIdName, out var requestText))
        {
            if (OrvanoId.TryParse<RequestId>(requestText, out var parsed, out var problem))
            {
                requestId = parsed;
            }
            else
            {
                errors.Add(IdError(RequestIdName, problem, "a request ID (req_...)"));
            }
        }

        if (errors.Count > 0)
        {
            var ordered = errors.OrderBy(e => IndexOf(e.Field)).ToList();
            throw new ApiException(PlatformErrors.ValidationFailed, "One or more filters are not valid. Every failure is in errors.", errors: ordered);
        }

        return new AuditFilters
        {
            ProjectId = projectId,
            ActorType = actorType,
            Actor = actor,
            Action = action,
            ActionFamily = family,
            TargetType = targetType,
            TargetId = targetId,
            OccurredFrom = from,
            OccurredUntil = until,
            RequestId = requestId,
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

    // An actor ID of one of the four kinds that can act; the kind it names is the actor type to match.
    private static (Guid Id, AuditActorType Type, FieldError? Error)? ParseActor(string text)
    {
        if (OrvanoId.TryParse<AccountId>(text, out var account, out var problem))
        {
            return (account.Value, AuditActorType.Account, null);
        }

        if (problem.Failure == IdParseFailure.WrongType && problem.Found is { } kind)
        {
            switch (kind.Prefix)
            {
                case var p when p == UserId.Prefix:
                    return (UserId.Parse(text, null).Value, AuditActorType.User, null);
                case var p when p == ApiKeyId.Prefix:
                    return (ApiKeyId.Parse(text, null).Value, AuditActorType.ApiKey, null);
                case var p when p == AgentTokenId.Prefix:
                    return (AgentTokenId.Parse(text, null).Value, AuditActorType.Agent, null);
                case var p when p == FunctionId.Prefix:
                    return (FunctionId.Parse(text, null).Value, AuditActorType.Function, null);
                default:
                    return (Guid.Empty, default, Error(ActorIdName, "invalid_value", $"actor_id is an account (acc_), user (usr_), API key (key_), agent (agt_) or function (fnc_) ID, not {kind.KindWithArticle} ID."));
            }
        }

        return (Guid.Empty, default, Error(ActorIdName, "invalid_format", "actor_id is an account (acc_), user (usr_), API key (key_), agent (agt_) or function (fnc_) ID."));
    }

    private static string KindOf(AuditActorType type) => type switch
    {
        AuditActorType.Account => "an account",
        AuditActorType.User => "a user",
        AuditActorType.ApiKey => "an API key",
        AuditActorType.Function => "a function",
        _ => "an agent",
    };

    internal static DateTimeOffset? Time(Dictionary<string, string> raw, string name, List<FieldError> errors)
    {
        if (!raw.TryGetValue(name, out var text))
        {
            return null;
        }

        if (Rfc3339().IsMatch(text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
        {
            return time.ToUniversalTime();
        }

        errors.Add(Error(name, "invalid_format", $"{name} is an RFC 3339 time with an offset and at most six fraction digits, such as 2026-12-01T09:30:00Z."));
        return null;
    }

    internal static FieldError IdError(string name, IdParseError problem, string expected) =>
        problem.Failure == IdParseFailure.WrongType && problem.Found is { } kind
            ? Error(name, "invalid_value", $"{name} is {expected}, not {kind.KindWithArticle} ID.")
            : Error(name, "invalid_format", $"{name} is {expected}.");

    internal static FieldError Error(string field, string code, string detail) => new("query", field, code, detail);

    [GeneratedRegex(@"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExactAction();

    [GeneratedRegex(@"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)?\.\*\z", RegexOptions.CultureInvariant)]
    private static partial Regex FamilyAction();

    [GeneratedRegex(@"^[a-z][a-z0-9_]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TargetTypePattern();

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,6})?([Zz]|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Rfc3339();
}
