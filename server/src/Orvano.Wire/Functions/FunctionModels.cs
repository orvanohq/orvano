using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Functions;

// The public shapes of the functions endpoints of spec 0055 ("API surface"), shared by orvano and the CLI.

/// <summary>A function: a name, a runtime and its builds (spec 0055, AC-5).</summary>
/// <param name="Id">The function.</param>
/// <param name="Name">Its name, unique in the project; it names the function in every path and never changes.</param>
/// <param name="Runtime">The runtime its next build uses: <c>node22</c>, <c>dart3</c> or <c>dotnet10</c>.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When its runtime last changed.</param>
/// <param name="LatestBuild">Its newest build, or null when it has none.</param>
/// <param name="TimeoutMs">How long one call may run, in milliseconds (spec 0060, AC-1).</param>
/// <param name="MemoryMb">Memory per run container, in MiB.</param>
/// <param name="Concurrency">How many run containers of its active deployment may serve calls at once.</param>
/// <param name="ActiveDeployment">The deployment its calls run, or null when none is active.</param>
/// <param name="Invoke">Who may call it (spec 0062, AC-1): <c>any</c>, <c>guests</c>, <c>users</c>, <c>user:&lt;id&gt;</c> or <c>label:&lt;label&gt;</c>. Empty: only server keys holding functions.write and function keys.</param>
/// <remarks>Named <c>FunctionInfo</c>, never <c>Function</c>: the SDK model would shadow the built in <c>Function</c> type of TypeScript and Dart.</remarks>
public sealed record FunctionInfo(
    FunctionId Id,
    string Name,
    string Runtime,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    LatestFunctionBuild? LatestBuild,
    int TimeoutMs,
    int MemoryMb,
    int Concurrency,
    ActiveFunctionDeployment? ActiveDeployment,
    IReadOnlyList<string> Invoke);

/// <summary>A function's active deployment, as its function answers it (spec 0060, AC-1).</summary>
/// <param name="Id">The deployment.</param>
/// <param name="BuildId">The build it runs.</param>
/// <param name="ActivatedAt">When it last became active.</param>
public sealed record ActiveFunctionDeployment(DeploymentId Id, BuildId BuildId, DateTimeOffset? ActivatedAt);

/// <summary>A deployment (spec 0060, AC-4): a succeeded build its function may run. At most one per function is active.</summary>
/// <param name="Id">The deployment.</param>
/// <param name="Function">The function's name.</param>
/// <param name="BuildId">The succeeded build it runs.</param>
/// <param name="Runtime">The build's runtime.</param>
/// <param name="BaseImage">The build's exact runtime image reference.</param>
/// <param name="Active">Whether the function's calls run it.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="ActivatedAt">The last time it became active, or null when it never was.</param>
public sealed record FunctionDeployment(
    DeploymentId Id,
    string Function,
    BuildId BuildId,
    string Runtime,
    string BaseImage,
    bool Active,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ActivatedAt);

/// <summary>A project secret (spec 0060, AC-7): its name and times. Its value is never answered.</summary>
/// <param name="Name">The environment variable name every function of the project gets it as.</param>
/// <param name="CreatedAt">When it was first set.</param>
/// <param name="UpdatedAt">When its value was last set.</param>
/// <remarks>Named <c>SecretInfo</c>, never <c>Secret</c>, so no SDK model reads as if it held a value.</remarks>
public sealed record SecretInfo(string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The newest build of a function, as its function answers it.</summary>
/// <param name="Id">The build.</param>
/// <param name="Status">Where it stands.</param>
/// <param name="CreatedAt">When it was started.</param>
public sealed record LatestFunctionBuild(BuildId Id, FunctionBuildStatus Status, DateTimeOffset CreatedAt);

/// <summary>Where a build stands. <c>succeeded</c>, <c>failed</c> and <c>canceled</c> are final.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FunctionBuildStatus>))]
public enum FunctionBuildStatus
{
    /// <summary>Waiting for the executor.</summary>
    [JsonStringEnumMemberName("queued")]
    Queued,

    /// <summary>Running in the executor's build sandbox.</summary>
    [JsonStringEnumMemberName("building")]
    Building,

    /// <summary>Built: the image is stored.</summary>
    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    /// <summary>Ended without an image; <c>failure</c> says why.</summary>
    [JsonStringEnumMemberName("failed")]
    Failed,

    /// <summary>Stopped by a cancel.</summary>
    [JsonStringEnumMemberName("canceled")]
    Canceled,
}

/// <summary>A build of a function (spec 0055, AC-9): uploaded source turned into an image by the executor.</summary>
/// <param name="Id">The build.</param>
/// <param name="Function">The function's name.</param>
/// <param name="Runtime">The runtime it was built on, fixed when it was started.</param>
/// <param name="BaseImage">The exact runtime image reference it was built from.</param>
/// <param name="BaseImageId">The <c>sha256:</c> ID of the base image the executor actually used, once it answered; else null.</param>
/// <param name="Status">Where it stands.</param>
/// <param name="Failure">Why it failed, or null.</param>
/// <param name="SourceBytes">The size of the checked source as a tar.</param>
/// <param name="SourceSha256">The SHA-256 of that tar, as hex.</param>
/// <param name="LogLines">How many log lines it has.</param>
/// <param name="LogTruncated">Whether its log reached the cap and later lines were dropped.</param>
/// <param name="CreatedAt">When it was started.</param>
/// <param name="StartedAt">When the executor accepted it, or null.</param>
/// <param name="FinishedAt">When it ended, or null while it runs.</param>
/// <param name="DurationMs">From accepted to ended in milliseconds, or null unless both are known.</param>
/// <param name="Deploy">Whether a deployment is made when it succeeds (spec 0060, AC-2).</param>
/// <param name="DeploymentId">Its deployment, or null when it has none.</param>
/// <param name="Git">For a build from a GitHub push or deploy now (spec 0066), where its source came from; else null.</param>
public sealed record FunctionBuild(
    BuildId Id,
    string Function,
    string Runtime,
    string BaseImage,
    string? BaseImageId,
    FunctionBuildStatus Status,
    FunctionBuildFailure? Failure,
    long SourceBytes,
    string SourceSha256,
    int LogLines,
    bool LogTruncated,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    long? DurationMs,
    bool Deploy,
    DeploymentId? DeploymentId,
    FunctionBuildGit? Git = null);

/// <summary>Where a build from GitHub took its source (spec 0066, AC-13).</summary>
/// <param name="Repository">The repository's <c>owner/name</c>.</param>
/// <param name="Branch">The branch.</param>
/// <param name="Commit">The commit, 40 lowercase hex characters.</param>
/// <param name="PushedAt">When the push reached Orvano, or when deploy now ran; builds of a function are made in this order.</param>
public sealed record FunctionBuildGit(string Repository, string Branch, string Commit, DateTimeOffset PushedAt);

/// <summary>Where a function deploys from on GitHub (spec 0066, AC-8): pushes to the branch build and deploy the folder.</summary>
/// <param name="Function">The function's name.</param>
/// <param name="RepositoryId">GitHub's repository ID; the link follows the repository through renames by it.</param>
/// <param name="Repository">The repository's <c>owner/name</c> as GitHub gave it when linked.</param>
/// <param name="Branch">The branch whose pushes deploy the function.</param>
/// <param name="Folder">The folder of the repository that holds the function, empty for the repository root.</param>
/// <param name="CreatedAt">When the link was made.</param>
/// <param name="UpdatedAt">When it last changed.</param>
/// <param name="LastBuild">The function's newest build from GitHub, or null.</param>
public sealed record FunctionGitHubLink(string Function, long RepositoryId, string Repository, string Branch, string Folder, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, FunctionGitHubLastBuild? LastBuild);

/// <summary>A function's newest build from GitHub.</summary>
/// <param name="Id">The build.</param>
/// <param name="Status">Its status.</param>
/// <param name="GitCommit">The commit it built.</param>
/// <param name="CreatedAt">When it was made.</param>
public sealed record FunctionGitHubLastBuild(BuildId Id, FunctionBuildStatus Status, string GitCommit, DateTimeOffset CreatedAt);

/// <summary>Links a function to a GitHub repository, branch and folder (spec 0066, AC-8).</summary>
public sealed class SetFunctionGitHubLinkRequest
{
    /// <summary>The repository as <c>owner/name</c>, which the GitHub App must be installed on.</summary>
    [Required]
    public string? Repository { get; init; }

    /// <summary>The branch whose pushes deploy the function: a valid git branch name of 1 to 255 bytes.</summary>
    [Required]
    public string? Branch { get; init; }

    /// <summary>The folder that holds the function, relative to the repository root, with no leading or trailing <c>/</c>. Empty or left out for the root.</summary>
    public string? Folder { get; init; }
}

/// <summary>Why a build failed.</summary>
/// <param name="Reason">One of <see cref="FunctionBuildFailures.All"/>, such as <c>exit_code</c> or <c>timeout</c>.</param>
/// <param name="ExitCode">The build command's exit code when the reason is <c>exit_code</c>; else null.</param>
public sealed record FunctionBuildFailure(string Reason, long? ExitCode);

/// <summary>The failure reasons of a build (spec 0055, Data model).</summary>
public static class FunctionBuildFailures
{
    /// <summary>The build command ended with a non zero exit code.</summary>
    public const string ExitCode = "exit_code";

    /// <summary>The build ran past Functions:Builds:Timeout.</summary>
    public const string Timeout = "timeout";

    /// <summary>The build ran out of memory.</summary>
    public const string OutOfMemory = "out_of_memory";

    /// <summary>The build wrote more than the executor's disk limit.</summary>
    public const string DiskLimit = "disk_limit";

    /// <summary>The build container did not start.</summary>
    public const string StartFailed = "start_failed";

    /// <summary>The executor refused the source.</summary>
    public const string SourceInvalid = "source_invalid";

    /// <summary>The executor found the source larger than its cap.</summary>
    public const string SourceTooLarge = "source_too_large";

    /// <summary>The stored source was gone when the build ran.</summary>
    public const string SourceMissing = "source_missing";

    /// <summary>GitHub refused the source for good: the App lost the repository or the commit, or it stayed unreachable (spec 0066).</summary>
    public const string SourceUnavailable = "source_unavailable";

    /// <summary>The executor does not allow the runtime image.</summary>
    public const string RuntimeUnavailable = "runtime_unavailable";

    /// <summary>The executor stayed busy past Functions:Builds:QueueTimeout.</summary>
    public const string QueueTimeout = "queue_timeout";

    /// <summary>The executor could not be reached past Functions:Builds:QueueTimeout.</summary>
    public const string ExecutorUnavailable = "executor_unavailable";

    /// <summary>The build was cut off: orvano stopped or lost it while it ran.</summary>
    public const string Interrupted = "interrupted";

    /// <summary>Anything else; the log names it.</summary>
    public const string Internal = "internal";

    /// <summary>Every reason, in the data model's order.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        ExitCode, Timeout, OutOfMemory, DiskLimit, StartFailed, SourceInvalid, SourceTooLarge, SourceMissing, RuntimeUnavailable,
        QueueTimeout, ExecutorUnavailable, Interrupted, Internal, SourceUnavailable,
    ];
}

/// <summary>The stream a log line came from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FunctionBuildLogSource>))]
public enum FunctionBuildLogSource
{
    /// <summary>The build's standard output.</summary>
    [JsonStringEnumMemberName("stdout")]
    Stdout = 1,

    /// <summary>The build's standard error.</summary>
    [JsonStringEnumMemberName("stderr")]
    Stderr = 2,

    /// <summary>A line from Orvano or the executor about the build, such as <c>log truncated</c>.</summary>
    [JsonStringEnumMemberName("system")]
    System = 3,
}

/// <summary>One stored line of a build's log.</summary>
/// <param name="Seq">Its place in the log, from 1 with no gaps.</param>
/// <param name="Stream">Where it came from.</param>
/// <param name="Text">The line without its line break, at most 16,384 UTF-8 bytes; control characters are kept.</param>
/// <param name="At">When Orvano stored it.</param>
public sealed record FunctionBuildLogLine(int Seq, FunctionBuildLogSource Stream, string Text, DateTimeOffset At);

/// <summary>A part of a build's log (<c>GET .../logs</c>).</summary>
/// <param name="Lines">The lines after <c>after</c>, in order.</param>
/// <param name="NextAfter">Send it as <c>after</c> to read on: the last <c>seq</c> returned, or <c>after</c> when none.</param>
/// <param name="Done">Whether the build is final and no line lies past <c>next_after</c>: the log is complete.</param>
/// <param name="Truncated">Whether the log reached the cap.</param>
public sealed record FunctionBuildLogPage(IReadOnlyList<FunctionBuildLogLine> Lines, int NextAfter, bool Done, bool Truncated);

/// <summary>A runtime a function can use (<c>GET /v1/function_runtimes</c>).</summary>
/// <param name="Id">The runtime ID, such as <c>node22</c>.</param>
/// <param name="Name">The display name, such as <c>Node.js 22</c>.</param>
/// <param name="Language"><c>javascript</c>, <c>dart</c> or <c>csharp</c>.</param>
/// <param name="Version">The upstream major version, such as <c>22</c>.</param>
/// <param name="Image">The exact image reference this instance builds with.</param>
public sealed record FunctionRuntimeBody(string Id, string Name, string Language, string Version, string Image);

/// <summary>Every runtime.</summary>
/// <param name="Items">The runtimes, in catalog order.</param>
public sealed record FunctionRuntimeList(IReadOnlyList<FunctionRuntimeBody> Items);
