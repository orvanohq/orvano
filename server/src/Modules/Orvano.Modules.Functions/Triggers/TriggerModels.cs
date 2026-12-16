using System.ComponentModel.DataAnnotations;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Triggers;

/// <summary>A new trigger on a function (spec 0064, AC-1): an event trigger with <c>events</c>, or a cron trigger with <c>cron</c>.</summary>
internal sealed class CreateTriggerRequest
{
    /// <summary><c>event</c> (runs the function when a matching event of the project happens) or <c>cron</c> (runs it on a schedule).</summary>
    [Required]
    public string? Kind { get; init; }

    /// <summary>
    /// For an event trigger: 1 to 20 event patterns, the same as a webhook's, such as <c>db.default.orders.created</c>, <c>db.default.orders.*</c>,
    /// <c>user.created</c> or <c>*</c>. Not for a cron trigger.
    /// </summary>
    public IReadOnlyList<string?>? Events { get; init; }

    /// <summary>For a cron trigger: a 5 field cron line, such as <c>0 9 * * *</c>. Not for an event trigger.</summary>
    public string? Cron { get; init; }

    /// <summary>For a cron trigger: the IANA time zone the cron line is read in, such as <c>Europe/Berlin</c>. Default <c>UTC</c>.</summary>
    public string? TimeZone { get; init; }

    /// <summary>A note for people, at most 200 characters.</summary>
    public string? Description { get; init; }

    /// <summary>Whether it fires. Default true.</summary>
    public bool? Enabled { get; init; }
}

/// <summary>A change to a trigger (spec 0064, AC-2). Its kind never changes; a field left out keeps its value.</summary>
internal sealed class UpdateTriggerRequest
{
    /// <summary>Not accepted: a trigger's kind never changes. Delete it and make a new one.</summary>
    public Optional<string?> Kind { get; init; }

    /// <summary>For an event trigger: the whole new list of 1 to 20 event patterns.</summary>
    public Optional<IReadOnlyList<string?>?> Events { get; init; }

    /// <summary>For a cron trigger: the new 5 field cron line.</summary>
    public Optional<string?> Cron { get; init; }

    /// <summary>For a cron trigger: the new IANA time zone.</summary>
    public Optional<string?> TimeZone { get; init; }

    /// <summary>A note for people, at most 200 characters; null clears it.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Whether it fires. Turning an event trigger on again never fires it for events that happened while it was off.</summary>
    public Optional<bool?> Enabled { get; init; }
}

/// <summary>A function's event or cron trigger (spec 0064, AC-4).</summary>
/// <param name="Id">The trigger ID (<c>trg_</c>), sent to the function as <c>Orvano-Trigger-Id</c>.</param>
/// <param name="Function">The function's name.</param>
/// <param name="Kind"><c>event</c> or <c>cron</c>.</param>
/// <param name="Events">An event trigger's patterns, as sent and in order; null for a cron trigger.</param>
/// <param name="Cron">A cron trigger's 5 field cron line; null for an event trigger.</param>
/// <param name="TimeZone">A cron trigger's IANA time zone; null for an event trigger.</param>
/// <param name="Description">The note for people, or null.</param>
/// <param name="Enabled">Whether it fires.</param>
/// <param name="NextRunAt">For an enabled cron trigger, the next time it fires; else null.</param>
/// <param name="DroppedFirings">Event firings dropped because the trigger or project had too many waiting, since the trigger was made.</param>
/// <param name="LastRun">The trigger's newest run, or null when it has none (or its runs were trimmed).</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="UpdatedAt">When it last changed.</param>
internal sealed record FunctionTrigger(
    TriggerId Id,
    string Function,
    string Kind,
    IReadOnlyList<string>? Events,
    string? Cron,
    string? TimeZone,
    string? Description,
    bool Enabled,
    DateTimeOffset? NextRunAt,
    long DroppedFirings,
    FunctionTriggerLastRun? LastRun,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A trigger's newest run (spec 0064, AC-4).</summary>
/// <param name="Id">The run ID (<c>run_</c>); read its logs with <c>function_run.get</c>.</param>
/// <param name="Outcome">How it ended, as a run's <c>outcome</c>.</param>
/// <param name="StartedAt">When it started.</param>
internal sealed record FunctionTriggerLastRun(RunId Id, string Outcome, DateTimeOffset StartedAt);

/// <summary>A function's triggers, oldest first (spec 0064, AC-2). Not paged: a function holds at most 10.</summary>
/// <param name="Data">The triggers.</param>
internal sealed record FunctionTriggerList(IReadOnlyList<FunctionTrigger> Data);

/// <summary>A stored trigger with its function's name.</summary>
internal sealed record TriggerRow(
    TriggerId Id,
    ProjectId ProjectId,
    FunctionId FunctionId,
    string FunctionName,
    string Kind,
    IReadOnlyList<string>? Events,
    string? Cron,
    string? TimeZone,
    string? Description,
    bool Enabled,
    DateTimeOffset ArmedAt,
    long DroppedFirings,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public const string EventKind = "event";

    public const string CronKind = "cron";

    public bool IsCron => Kind == CronKind;

    /// <summary>The fields events and audit diffs carry (AC-19): never a body or a key.</summary>
    public IReadOnlyList<(string Name, object? Value)> Fields() =>
    [
        ("function", FunctionName), ("kind", Kind), ("events", Events), ("cron", Cron), ("time_zone", TimeZone), ("description", Description),
        ("enabled", Enabled),
    ];

    public FunctionTriggerChanged Changed(IReadOnlyList<string> changed) =>
        new(Id, FunctionId, FunctionName, Kind, Events, Cron, TimeZone, Enabled, changed);

    public FunctionTrigger ToWire(DateTimeOffset now, FunctionTriggerLastRun? lastRun) =>
        new(Id, FunctionName, Kind, Events, Cron, TimeZone, Description, Enabled, TriggerRules.NextRun(this, now), DroppedFirings, lastRun, CreatedAt, UpdatedAt);
}
