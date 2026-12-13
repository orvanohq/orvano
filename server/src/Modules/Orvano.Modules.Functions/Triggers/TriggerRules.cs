using Microsoft.AspNetCore.Http;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Scheduling;
using Orvano.Modules.Functions.Functions;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Functions.Triggers;

/// <summary>The checks a trigger's fields pass (spec 0064, AC-1, AC-5, AC-6). Pure, apart from the clock passed in.</summary>
internal static class TriggerRules
{
    /// <summary>Event patterns per trigger (AC-1).</summary>
    public const int MaxPatterns = 20;

    /// <summary>The most characters a description holds.</summary>
    public const int MaxDescription = 200;

    /// <summary>The window a cron line must run within (AC-5).</summary>
    public static readonly TimeSpan CronHorizon = TimeSpan.FromDays(366);

    /// <summary>The patterns as stored, or the <c>422</c> naming the first bad one.</summary>
    public static (IReadOnlyList<string>? Events, ProblemResult? Problem) Events(IReadOnlyList<string?>? texts)
    {
        if (EventPatternSet.Parse(texts, MaxPatterns, "trigger", out var problem) is not { } patterns)
        {
            return (null, FunctionsErrors.TriggerEventPatternInvalid.Problem(problem!));
        }

        return (patterns.Texts, null);
    }

    /// <summary>The cron line and zone as stored, or the <c>422</c> for the zone or the line (AC-5).</summary>
    public static (CronSchedule? Schedule, ProblemResult? Problem) Cron(string cron, string timeZone, DateTimeOffset now)
    {
        if (!IsKnownZone(timeZone))
        {
            return (null, FunctionsErrors.TriggerTimeZoneInvalid.Problem($"The time zone '{Shorten(timeZone)}' is not an IANA time zone this server knows."));
        }

        if (!CronSchedule.TryParse(cron, timeZone, out var schedule, out var error))
        {
            return (null, FunctionsErrors.TriggerCronInvalid.Problem(error));
        }

        if (schedule.Next(now) is not { } next || next - now > CronHorizon)
        {
            return (null, FunctionsErrors.TriggerCronInvalid.Problem($"The cron line '{schedule.Cron}' never runs within the next 366 days."));
        }

        return (schedule, null);
    }

    /// <summary>A description's field error, when it is too long.</summary>
    public static void Description(string? description, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (description is { Length: > MaxDescription })
        {
            errors.Add(new FieldError("body", "description", "too_long", $"description is at most {MaxDescription} characters."));
        }
    }

    /// <summary>The next time an enabled cron trigger fires, strictly after <paramref name="now"/>; null otherwise (AC-4).</summary>
    public static DateTimeOffset? NextRun(TriggerRow trigger, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        return trigger.IsCron && trigger.Enabled && CronSchedule.TryParse(trigger.Cron, trigger.TimeZone, out var schedule, out _) ? schedule.Next(now) : null;
    }

    /// <summary>
    /// Whether this agent must be refused (AC-6): an agent token without <c>admin</c> may not make a trigger, nor point one at new
    /// events or times, because the run it starts holds a key that passes table rules.
    /// </summary>
    public static bool IsAgentUnderRules(ITenantContext tenant, HttpContext http) => InvokeRules.IsAgentUnderRules(tenant, http);

    /// <summary>The refusal of <see cref="IsAgentUnderRules"/>.</summary>
    public static ProblemResult AdminRequired(string change) =>
        Infrastructure.Api.Access.AccessErrors.AgentApprovalRequired.Problem(
            $"{change}, and a triggered run holds a key that passes table rules and receives rows this agent's rules may hide, so this agent token needs the admin scope. A person, or an agent token holding admin, must make this change.");

    private static bool IsKnownZone(string timeZone)
    {
        if (string.IsNullOrWhiteSpace(timeZone) || timeZone.Length > 100)
        {
            return false;
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
            return true;
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }

    private static string Shorten(string text) => text.Length <= 64 ? text : string.Concat(text.AsSpan(0, 64), "…");
}
