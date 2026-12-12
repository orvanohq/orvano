using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The function and build events of spec 0055 (AC-14). No payload holds an image ID, a byte of source or a log line.

/// <summary>The payload of the <c>function.created</c> and <c>function.updated</c> events.</summary>
/// <param name="FunctionId">The function.</param>
/// <param name="Name">Its name.</param>
/// <param name="Runtime">Its runtime after the change.</param>
public sealed record FunctionChanged(FunctionId FunctionId, string Name, string Runtime)
{
    /// <summary>The type of a new function.</summary>
    public const string CreatedType = "function.created";

    /// <summary>The type of a runtime change.</summary>
    public const string UpdatedType = "function.updated";

    /// <summary><c>function.created</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionChanged> Created { get; } = new(
        CreatedType,
        "A function was created",
        "Sent when a developer or an agent creates a function, with its name and runtime. It has no build yet.",
        OrvanoJsonContext.Default.FunctionChanged);

    /// <summary><c>function.updated</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionChanged> Updated { get; } = new(
        UpdatedType,
        "A function's runtime changed",
        "Sent when a function's runtime changes. The next build uses it; images already built keep theirs.",
        OrvanoJsonContext.Default.FunctionChanged);
}

/// <summary>The payload of the <c>function.deleted</c> event.</summary>
/// <param name="FunctionId">The deleted function.</param>
/// <param name="Name">Its name.</param>
/// <param name="Runtime">Its runtime.</param>
/// <param name="BuildsDeleted">How many builds were deleted with it; none of them sends its own event.</param>
/// <param name="BuildsActive">How many of those were still queued or building, and were stopped.</param>
public sealed record FunctionDeleted(FunctionId FunctionId, string Name, string Runtime, long BuildsDeleted, long BuildsActive)
{
    /// <summary>The event type.</summary>
    public const string Type = "function.deleted";

    /// <summary>The definition, registered by the Functions module.</summary>
    public static EventDefinition<FunctionDeleted> Definition { get; } = new(
        Type,
        "A function was deleted",
        "Sent when a function is deleted with every build, log and image it had. The builds send no events of their own; builds_deleted and builds_active count them.",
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
public sealed record FunctionBuildChanged(
    BuildId BuildId,
    FunctionId FunctionId,
    string Function,
    string Runtime,
    string BaseImage,
    string Status,
    string? FailureReason,
    long? ExitCode,
    long? DurationMs)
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
