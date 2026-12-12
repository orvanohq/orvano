using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Dev;

// ---- state.json (spec 0059, "Data model sketch") ------------------------------------------------------------------

/// <summary>A local stack's <c>state.json</c>: what was made, and which seed steps are done.</summary>
internal sealed class DevState
{
    public int Version { get; set; } = 1;

    public string Name { get; set; } = "";

    public int Port { get; set; }

    public string ImageTag { get; set; } = "";

    /// <summary><c>cli</c> (the CLI's version) or <c>flag</c> (<c>--image-tag</c>).</summary>
    public string ImageTagSource { get; set; } = DevStack.TagFromCli;

    public string? RuntimeRegistry { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public string SandboxPool { get; set; } = "";

    public DevAdmin Admin { get; set; } = new();

    public bool Claimed { get; set; }

    public bool SmtpSaved { get; set; }

    public DevProject? Project { get; set; }
}

internal sealed class DevAdmin
{
    public string Email { get; set; } = "";

    public string Password { get; set; } = "";

    /// <summary>Whether a finished run has printed the password once.</summary>
    public bool Shown { get; set; }
}

internal sealed record DevProject(string Id, string Name);

// ---- What the seed sends and reads (the contract; only the fields the CLI uses) -----------------------------------

internal sealed record DevClaimRequest(string SetupToken, string Email, string Name, string Password, string OrganizationName);

internal sealed record DevSignInRequest(string Email, string Password);

internal sealed record DevSessionBody(SessionTimes Session, SessionAccount Account, string? Role, string Access, string? CsrfToken);

internal sealed record DevSmtpRequest(string Host, int Port, string Security, string FromAddress, string FromName);

internal sealed record DevCreateProjectRequest(string Name);

// ---- What the dev commands print with --json ----------------------------------------------------------------------

internal sealed record DevAdminResult(string Email, string? Password);

internal sealed record DevUpResult(
    string Name,
    string State,
    string Url,
    string ConsoleUrl,
    string MailUrl,
    string ImageTag,
    DevAdminResult Admin,
    DevProject? Project,
    string? Linked,
    bool Created);

/// <summary>What a <c>--dry-run</c> would do: the files, the Docker commands and the seed steps still to run.</summary>
internal sealed record DevPlanResult(
    bool DryRun,
    string Name,
    string Command,
    string Folder,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Docker,
    IReadOnlyList<string> Steps);

internal sealed record DevServiceStatus(string Service, string State, string? Health);

internal sealed record DevStatusResult(
    string Name,
    string State,
    string? Url,
    string? MailUrl,
    string? ImageTag,
    DevAdminResult? Admin,
    DevProject? Project,
    IReadOnlyList<DevServiceStatus> Services);

internal sealed record DevStopResult(string Name, bool WasRunning);

internal sealed record DevResetResult(string Name, bool Removed, bool CredentialRemoved);

internal sealed record DevLogLine(string Service, string Text);

internal sealed record DevLogsResult(IReadOnlyList<DevLogLine> Lines);

/// <summary>The dev commands' own JSON types, through source generation like <see cref="CliJsonContext"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DictionaryKeyPolicy = JsonKnownNamingPolicy.Unspecified,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(DevState))]
[JsonSerializable(typeof(DevClaimRequest))]
[JsonSerializable(typeof(DevSignInRequest))]
[JsonSerializable(typeof(DevSessionBody))]
[JsonSerializable(typeof(DevSmtpRequest))]
[JsonSerializable(typeof(DevCreateProjectRequest))]
[JsonSerializable(typeof(DevUpResult))]
[JsonSerializable(typeof(DevPlanResult))]
[JsonSerializable(typeof(DevStatusResult))]
[JsonSerializable(typeof(DevStopResult))]
[JsonSerializable(typeof(DevResetResult))]
[JsonSerializable(typeof(DevLogsResult))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class DevJsonContext : JsonSerializerContext;
