using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The function and build events of spec 0055 (AC-14). No payload holds an image ID, a byte of source or a log line.

/// <summary>The payload of the <c>function.created</c> and <c>function.updated</c> events.</summary>
/// <param name="FunctionId">The function.</param>
/// <param name="Name">Its name.</param>
/// <param name="Runtime">Its runtime after the change.</param>
/// <param name="TimeoutMs">Its timeout after the change, in milliseconds (spec 0060, AC-12).</param>
/// <param name="MemoryMb">Its memory per run container after the change, in MiB.</param>
/// <param name="Concurrency">Its concurrency after the change.</param>
/// <param name="Invoke">Who may call it after the change (spec 0062, AC-1): principals from the rule language; empty means only server keys and function keys.</param>
public sealed record FunctionChanged(FunctionId FunctionId, string Name, string Runtime, int TimeoutMs, int MemoryMb, int Concurrency, IReadOnlyList<string> Invoke)
{
    /// <summary>The type of a new function.</summary>
    public const string CreatedType = "function.created";

    /// <summary>The type of a runtime change.</summary>
    public const string UpdatedType = "function.updated";

    /// <summary><c>function.created</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionChanged> Created { get; } = new(
        CreatedType,
        "A function was created",
        "Sent when a developer or an agent creates a function, with its name, runtime, limits and invoke rule. It has no build yet.",
        OrvanoJsonContext.Default.FunctionChanged);

    /// <summary><c>function.updated</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionChanged> Updated { get; } = new(
        UpdatedType,
        "A function's runtime, limits or invoke rule changed",
        "Sent when a function's runtime, timeout, memory, concurrency or invoke rule changes. The next build uses the runtime, images already built keep theirs; the next call uses the limits and the rule.",
        OrvanoJsonContext.Default.FunctionChanged);
}

/// <summary>The payload of the <c>function.deleted</c> event.</summary>
/// <param name="FunctionId">The deleted function.</param>
/// <param name="Name">Its name.</param>
/// <param name="Runtime">Its runtime.</param>
/// <param name="BuildsDeleted">How many builds were deleted with it; none of them sends its own event.</param>
/// <param name="BuildsActive">How many of those were still queued or building, and were stopped.</param>
/// <param name="TimeoutMs">Its timeout, in milliseconds (spec 0060, AC-12).</param>
/// <param name="MemoryMb">Its memory per run container, in MiB.</param>
/// <param name="Concurrency">Its concurrency.</param>
/// <param name="DeploymentsDeleted">How many deployments were deleted with it; none of them sends its own event.</param>
/// <param name="ApprovalId">The approval this delete ran for (spec 0067), or <see langword="null"/> (left out) for a direct delete.</param>
public sealed record FunctionDeleted(FunctionId FunctionId, string Name, string Runtime, long BuildsDeleted, long BuildsActive, int TimeoutMs, int MemoryMb,
    int Concurrency, long DeploymentsDeleted,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovalId? ApprovalId = null)
{
    /// <summary>The event type.</summary>
    public const string Type = "function.deleted";

    /// <summary>The definition, registered by the Functions module.</summary>
    public static EventDefinition<FunctionDeleted> Definition { get; } = new(
        Type,
        "A function was deleted",
        "Sent when a function is deleted with every deployment, build, log and image it had. The builds and deployments send no events of their own; builds_deleted, builds_active and deployments_deleted count them.",
        OrvanoJsonContext.Default.FunctionDeleted);
}

/// <summary>The payload of the <c>function_build.*</c> events.</summary>
/// <param name="BuildId">The build.</param>
/// <param name="FunctionId">Its function.</param>
/// <param name="Function">The function's name.</param>
/// <param name="Runtime">The runtime it builds on.</param>
/// <param name="BaseImage">The exact runtime image reference.</param>
/// <param name="Status">Its status after the change.</param>
/// <param name="FailureReason">When it failed, why; else null.</param>
/// <param name="ExitCode">When it failed with <c>exit_code</c>, the code; else null.</param>
/// <param name="DurationMs">When it is final and was accepted, from accepted to ended in milliseconds; else null.</param>
/// <param name="Deploy">Whether a deployment is made when it succeeds (spec 0060, AC-2).</param>
/// <param name="SourceFormat">Where the source came from: <c>zip</c>, <c>tar_gz</c>, <c>inline</c> or <c>github</c> (spec 0066, AC-13).</param>
/// <param name="GitCommit">For a <c>github</c> build, the commit it builds; else null.</param>
public sealed record FunctionBuildChanged(
    BuildId BuildId,
    FunctionId FunctionId,
    string Function,
    string Runtime,
    string BaseImage,
    string Status,
    string? FailureReason,
    long? ExitCode,
    long? DurationMs,
    bool Deploy,
    string SourceFormat,
    string? GitCommit)
{
    /// <summary><c>function_build.created</c>.</summary>
    public const string CreatedType = "function_build.created";

    /// <summary><c>function_build.started</c>.</summary>
    public const string StartedType = "function_build.started";

    /// <summary><c>function_build.succeeded</c>.</summary>
    public const string SucceededType = "function_build.succeeded";

    /// <summary><c>function_build.failed</c>.</summary>
    public const string FailedType = "function_build.failed";

    /// <summary><c>function_build.canceled</c>.</summary>
    public const string CanceledType = "function_build.canceled";

    /// <summary><c>function_build.deleted</c>.</summary>
    public const string DeletedType = "function_build.deleted";

    /// <summary><c>function_build.created</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionBuildChanged> Created { get; } = new(
        CreatedType,
        "A function build was queued",
        "Sent when source is uploaded for a function and its build is queued, with the runtime image it will build on.",
        OrvanoJsonContext.Default.FunctionBuildChanged);

    /// <summary><c>function_build.started</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionBuildChanged> Started { get; } = new(
        StartedType,
        "A function build started",
        "Sent when the executor accepts a queued build and its build container starts.",
        OrvanoJsonContext.Default.FunctionBuildChanged);

    /// <summary><c>function_build.succeeded</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionBuildChanged> Succeeded { get; } = new(
        SucceededType,
        "A function build succeeded",
        "Sent when a build ends with a stored image, with how long it took.",
        OrvanoJsonContext.Default.FunctionBuildChanged);

    /// <summary><c>function_build.failed</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionBuildChanged> Failed { get; } = new(
        FailedType,
        "A function build failed",
        "Sent when a build ends without an image: its command failed, it passed a limit, its source was refused, the executor stayed away or it was cut off. failure_reason says which.",
        OrvanoJsonContext.Default.FunctionBuildChanged);

    /// <summary><c>function_build.canceled</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionBuildChanged> Canceled { get; } = new(
        CanceledType,
        "A function build was canceled",
        "Sent when a queued or running build is canceled. A running build's container is stopped and removed.",
        OrvanoJsonContext.Default.FunctionBuildChanged);

    /// <summary><c>function_build.deleted</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionBuildChanged> Deleted { get; } = new(
        DeletedType,
        "A function build was deleted",
        "Sent when a finished build is deleted with its log and source; its image is removed.",
        OrvanoJsonContext.Default.FunctionBuildChanged);
}

/// <summary>The payload of the <c>function_deployment.created</c> and <c>function_deployment.deleted</c> events (spec 0060, AC-12).</summary>
/// <param name="DeploymentId">The deployment.</param>
/// <param name="FunctionId">Its function.</param>
/// <param name="Function">The function's name.</param>
/// <param name="BuildId">The build it runs.</param>
/// <param name="Runtime">The build's runtime.</param>
/// <param name="Active">Whether it is the function's active deployment after the change (always false once deleted).</param>
public sealed record FunctionDeploymentChanged(DeploymentId DeploymentId, FunctionId FunctionId, string Function, BuildId BuildId, string Runtime, bool Active)
{
    /// <summary><c>function_deployment.created</c>.</summary>
    public const string CreatedType = "function_deployment.created";

    /// <summary><c>function_deployment.deleted</c>.</summary>
    public const string DeletedType = "function_deployment.deleted";

    /// <summary><c>function_deployment.created</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionDeploymentChanged> Created { get; } = new(
        CreatedType,
        "A function deployment was made",
        "Sent when a succeeded build becomes a deployment of its function, by hand or when a build started with deploy succeeds. active says whether its function's calls run it now.",
        OrvanoJsonContext.Default.FunctionDeploymentChanged);

    /// <summary><c>function_deployment.deleted</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionDeploymentChanged> Deleted { get; } = new(
        DeletedType,
        "A function deployment was deleted",
        "Sent when an inactive deployment is deleted with its build, whose function_build.deleted follows in the same change; its image is removed.",
        OrvanoJsonContext.Default.FunctionDeploymentChanged);
}

/// <summary>The payload of the <c>function_deployment.activated</c> event (spec 0060, AC-12).</summary>
/// <param name="DeploymentId">The deployment now active.</param>
/// <param name="FunctionId">Its function.</param>
/// <param name="Function">The function's name.</param>
/// <param name="BuildId">The build it runs.</param>
/// <param name="PreviousDeploymentId">The deployment that was active before, or null when none was.</param>
public sealed record FunctionDeploymentActivated(DeploymentId DeploymentId, FunctionId FunctionId, string Function, BuildId BuildId, DeploymentId? PreviousDeploymentId)
{
    /// <summary>The event type.</summary>
    public const string Type = "function_deployment.activated";

    /// <summary>The definition, registered by the Functions module.</summary>
    public static EventDefinition<FunctionDeploymentActivated> Definition { get; } = new(
        Type,
        "A function deployment became active",
        "Sent when a deployment becomes the one its function's calls run: a rollback, a deployment made active by hand, or a build started with deploy that succeeded. The next call runs it.",
        OrvanoJsonContext.Default.FunctionDeploymentActivated);
}

/// <summary>The payload of the <c>secret.*</c> events (spec 0060, AC-12): the name only, never the value or anything made from it.</summary>
/// <param name="Name">The secret's name.</param>
public sealed record SecretChanged(string Name)
{
    /// <summary><c>secret.created</c>.</summary>
    public const string CreatedType = "secret.created";

    /// <summary><c>secret.updated</c>.</summary>
    public const string UpdatedType = "secret.updated";

    /// <summary><c>secret.deleted</c>.</summary>
    public const string DeletedType = "secret.deleted";

    /// <summary><c>secret.created</c>, registered by the Functions module.</summary>
    public static EventDefinition<SecretChanged> Created { get; } = new(
        CreatedType,
        "A project secret was created",
        "Sent when a project secret is set for a name the project did not have. Carries the name only; the next function call gets it as an environment variable.",
        OrvanoJsonContext.Default.SecretChanged);

    /// <summary><c>secret.updated</c>, registered by the Functions module.</summary>
    public static EventDefinition<SecretChanged> Updated { get; } = new(
        UpdatedType,
        "A project secret's value changed",
        "Sent when an existing project secret is set again. Carries the name only, never the value; the next function call gets the new value.",
        OrvanoJsonContext.Default.SecretChanged);

    /// <summary><c>secret.deleted</c>, registered by the Functions module.</summary>
    public static EventDefinition<SecretChanged> Deleted { get; } = new(
        DeletedType,
        "A project secret was deleted",
        "Sent when a project secret is deleted. The next function call no longer gets it.",
        OrvanoJsonContext.Default.SecretChanged);
}

/// <summary>
/// The payload of the <c>function_trigger.*</c> events (spec 0064, AC-1, AC-2): the trigger's settings, never a body, key or
/// secret. Not deliverable, so a trigger change never fires a trigger.
/// </summary>
/// <param name="TriggerId">The trigger.</param>
/// <param name="FunctionId">Its function.</param>
/// <param name="Function">The function's name.</param>
/// <param name="Kind"><c>event</c> or <c>cron</c>.</param>
/// <param name="Events">The event patterns of an event trigger, or null.</param>
/// <param name="Cron">The cron line of a cron trigger, or null.</param>
/// <param name="TimeZone">The time zone of a cron trigger, or null.</param>
/// <param name="Enabled">Whether it fires after the change (false once deleted).</param>
/// <param name="Changed">The fields an update changed; empty for a create or delete.</param>
public sealed record FunctionTriggerChanged(TriggerId TriggerId, FunctionId FunctionId, string Function, string Kind, IReadOnlyList<string>? Events, string? Cron,
    string? TimeZone, bool Enabled, IReadOnlyList<string> Changed)
{
    /// <summary><c>function_trigger.created</c>.</summary>
    public const string CreatedType = "function_trigger.created";

    /// <summary><c>function_trigger.updated</c>.</summary>
    public const string UpdatedType = "function_trigger.updated";

    /// <summary><c>function_trigger.deleted</c>.</summary>
    public const string DeletedType = "function_trigger.deleted";

    /// <summary><c>function_trigger.created</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionTriggerChanged> Created { get; } = new(
        CreatedType,
        "A function trigger was made",
        "Sent when an event or cron trigger is added to a function. An event trigger fires only for events that happen after it.",
        OrvanoJsonContext.Default.FunctionTriggerChanged);

    /// <summary><c>function_trigger.updated</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionTriggerChanged> Updated { get; } = new(
        UpdatedType,
        "A function trigger changed",
        "Sent when a trigger's patterns, cron line, time zone, description or on and off state change. changed names the fields.",
        OrvanoJsonContext.Default.FunctionTriggerChanged);

    /// <summary><c>function_trigger.deleted</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionTriggerChanged> Deleted { get; } = new(
        DeletedType,
        "A function trigger was deleted",
        "Sent when a trigger is deleted by itself; its queued firings and its schedule go with it. A function's delete removes its triggers without this event.",
        OrvanoJsonContext.Default.FunctionTriggerChanged);
}
