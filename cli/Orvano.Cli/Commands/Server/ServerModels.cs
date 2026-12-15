using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orvano.Cli.Commands.Server;

// ---- What the setup sends and reads (the contract; only the fields the CLI uses) -----------------------------------

internal sealed record ServerSetupStatus(bool Claimed);

internal sealed record ServerClaimRequest(string SetupToken, string Email, string Name, string Password, string OrganizationName);

internal sealed record ServerSessionBody(string? Role, string Access, string? CsrfToken);

internal sealed record ServerSmtpRequest(
    string Host,
    int Port,
    string Security,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Username,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Password,
    string FromAddress,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FromName);

internal sealed record ServerTestEmailRequest(string To);

// ---- What orvano server init prints with --json (AC-15, AC-17) -----------------------------------------------------

internal sealed record ServerInitResult(
    string Dir,
    string Domain,
    string Url,
    string Version,
    bool Claimed,
    bool AlreadyClaimed,
    string Smtp,
    string Https,
    IReadOnlyList<string> Warnings);

internal sealed record ServerPlanFile(string Path, string Mode, string Action);

internal sealed record ServerPlanResult(
    bool DryRun,
    string Dir,
    string? Domain,
    string Version,
    IReadOnlyList<ServerPlanFile> Files,
    IReadOnlyList<string> Generated,
    IReadOnlyList<string> Commands,
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Warnings);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DictionaryKeyPolicy = JsonKnownNamingPolicy.Unspecified,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ServerSetupStatus))]
[JsonSerializable(typeof(ServerClaimRequest))]
[JsonSerializable(typeof(ServerSessionBody))]
[JsonSerializable(typeof(ServerSmtpRequest))]
[JsonSerializable(typeof(ServerTestEmailRequest))]
[JsonSerializable(typeof(ServerInitResult))]
[JsonSerializable(typeof(ServerPlanResult))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class ServerJsonContext : JsonSerializerContext;
