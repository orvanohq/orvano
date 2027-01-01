using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Orvano.Cli.Core;

// ---- What the API answers and takes (spec 0031 and the contract). Only the fields the CLI reads. -----------------

internal sealed record SetupStatus(bool Claimed);

internal sealed record CliLoginStartRequest(string ClientName);

internal sealed record CliLoginStart(string DeviceCode, string UserCode, string VerificationUrl, DateTimeOffset ExpiresAt, int ExpiresIn, int Interval);

internal sealed record CliLoginExchangeRequest(string DeviceCode);

internal sealed record SessionTimes(string Id, string Kind, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, DateTimeOffset IdleExpiresAt, DateTimeOffset ExpiresAt);

internal sealed record SessionAccount(string Id, string Email, string Name);

internal sealed record SessionOrganization(string Id, string Name, string Slug);

internal sealed record SessionBody(SessionTimes Session, SessionAccount Account, SessionOrganization? Organization, string? Role, string Access);

internal sealed record CliLoginToken(
    string? Token,
    int SessionsEnded,
    IReadOnlyList<string> EndedClientNames,
    SessionTimes Session,
    SessionAccount Account,
    SessionOrganization? Organization,
    string? Role,
    string Access);

internal sealed record ProjectBody(string Id, string Name);

/// <summary>Spec 0036: <c>schema.types</c>, a generated types file.</summary>
internal sealed record DbTypes(string Lang, int SchemaVersion, string FileName, string Content);

internal sealed record ProjectPage(IReadOnlyList<ProjectBody> Data, string? NextCursor);

internal sealed record MigrationWarning(int Operation, string Kind, string Target, string Message);

internal sealed record MigrationBody(
    string Id,
    string Status,
    string? Description,
    IReadOnlyList<string> Sql,
    IReadOnlyList<MigrationWarning> Warnings,
    IReadOnlyList<string> Confirm,
    long? Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset? AppliedAt,
    PendingApproval? PendingApproval = null,
    IReadOnlyList<JsonElement>? Operations = null);

/// <summary>Spec 0061: an agent's apply that waits for a person's approval.</summary>
internal sealed record PendingApproval(string Id, string Status, DateTimeOffset ExpiresAt);

/// <summary>Spec 0061, AC-20: the file whose apply waits for approval, in the <c>cli.approval_pending</c> error.</summary>
/// <summary>Spec 0067: the body of a <c>request_delete</c>.</summary>
internal sealed record DeleteApprovalRequestBody(string? Reason);

/// <summary>Spec 0067: what a <c>request_delete</c> answers.</summary>
internal sealed record DeleteRequestAnswerBody(PendingApproval PendingApproval);

internal sealed record PendingFileApproval(string File, string MigrationId, PendingApproval PendingApproval);

internal sealed record MigrationPage(IReadOnlyList<MigrationBody> Data, string? NextCursor);

internal sealed record PlanMigrationRequest(string? Description, IReadOnlyList<JsonElement> Operations);

internal sealed record ApplyMigrationRequest(
    IReadOnlyList<string> Confirm,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

internal sealed record SchemaBody(long Version);

/// <summary>What a dry run answers instead of the real response (spec 0006).</summary>
internal sealed record DryRunEnvelope(bool DryRun, int Status, JsonElement? Result);

/// <summary>A problem body, read leniently: a field the server left out stays null.</summary>
internal sealed record ApiProblem(string? Code, string? Title, int? Status, string? Detail, string? Hint, string? DocsUrl, string? RequestId, IReadOnlyList<ApiFieldError>? Errors);

internal sealed record ApiFieldError(string? In, string? Field, string? Code, string? Detail);

// ---- The CLI's own files ------------------------------------------------------------------------------------------

/// <summary><c>credentials.json</c> (spec 0031, "Files").</summary>
internal sealed class CredentialsFile
{
    public int Version { get; set; } = 1;

    public string? DefaultUrl { get; set; }

    public Dictionary<string, StoredCredential> Instances { get; set; } = new(StringComparer.Ordinal);
}

internal sealed record StoredCredential(string Token, string? SessionId, string? AccountEmail, DateTimeOffset? ExpiresAt, DateTimeOffset SavedAt);

/// <summary><c>.orvano/link.json</c>.</summary>
internal sealed record LinkFile(int Version, string Url, string ProjectId, string ProjectName);

/// <summary>A migration file's body: exactly an <c>operations</c> array.</summary>
internal sealed record MigrationFileBody(IReadOnlyList<JsonElement> Operations);

// ---- What the CLI prints with --json (spec 0031, "Output") --------------------------------------------------------

internal sealed record ErrorBody(
    string Code,
    string Title,
    int? Status,
    string Detail,
    string? Hint,
    IReadOnlyList<CliFieldError> Errors,
    string? RequestId,
    string? DocsUrl,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonNode? Applied = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PendingFileApproval? Pending = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PendingApproval? Approval = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonNode? Plan = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonArray? Left = null);

internal sealed record ErrorOutput(ErrorBody Error, int ExitCode);

internal sealed record DevicePrompt(string UserCode, string VerificationUrl, DateTimeOffset ExpiresAt, bool BrowserOpened);

/// <summary>The body of <c>project.create</c> that <c>orvano init --new-project</c> sends (spec 0079).</summary>
internal sealed record InitCreateProjectRequest(string Name);

internal sealed record ProjectRef(string Id, string? Name);

// Spec 0033: agent tokens.
internal sealed record AgentTokenIssuer(string Id, string? Name);

// Spec 0063: the MCP client a token was issued to through an OAuth sign in; both null once the client is trimmed.
internal sealed record AgentTokenOAuthClient(string Id, string? ClientId, string? Name);

internal sealed record AgentTokenBody(
    string Id,
    string ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    bool DryRunOnly,
    string SecretHint,
    string Status,
    AgentTokenIssuer IssuedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    string? RevokedReason,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset CreatedAt,
    [property: JsonPropertyName("oauth_client")] AgentTokenOAuthClient? OAuthClient = null)
{
    /// <summary>Where the token came from (spec 0063, AC-23): <c>person</c>, or <c>oauth:&lt;client name&gt;</c>.</summary>
    public string Source => OAuthClient is null ? "person" : $"oauth:{OAuthClient.Name ?? OAuthClient.ClientId ?? OAuthClient.Id}";
}

internal sealed record NewAgentTokenBody(
    string Id,
    string ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    bool DryRunOnly,
    string SecretHint,
    string Status,
    AgentTokenIssuer IssuedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset CreatedAt,
    string? Token);

internal sealed record CurrentAgentTokenBody(
    string Id,
    ProjectBody Project,
    string Name,
    IReadOnlyList<string> Scopes,
    bool DryRunOnly,
    string SecretHint,
    string Status,
    AgentTokenIssuer IssuedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset CreatedAt);

internal sealed record AgentTokenPage(IReadOnlyList<AgentTokenBody> Data, string? NextCursor);

internal sealed record CreateAgentTokenRequest(
    string Name,
    IReadOnlyList<string> Scopes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ExpiresInSeconds,
    bool DryRunOnly);

internal sealed record AgentLoginResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    string Url,
    string Kind,
    CurrentAgentTokenBody Agent,
    bool Saved,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Token);

internal sealed record AgentWhoamiResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    string Url,
    string Kind,
    string Credential,
    CurrentAgentTokenBody Agent);

internal sealed record AgentTokenListResult(ProjectRef Project, IReadOnlyList<AgentTokenBody> Data);

internal sealed record AgentTokenCreateResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    NewAgentTokenBody AgentToken);

// Spec 0072: orvano mcp --dry-run --json. The token's id is null for one not issued.
internal sealed record McpDryRunToken(string? Id, string Name, IReadOnlyList<string> Scopes, bool DryRunOnly, DateTimeOffset ExpiresAt);

internal sealed record McpDryRunResult(bool DryRun, string Instance, ProjectRef Project, McpDryRunToken AgentToken, bool Issued);

internal sealed record AgentTokenRevokeResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Id,
    bool Revoked);

// Spec 0044: room rules.
internal sealed record RoomRuleBody(string Prefix, IReadOnlyList<string> Join, IReadOnlyList<string> Send, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

internal sealed record RoomRulePage(IReadOnlyList<RoomRuleBody> Data, string? NextCursor);

internal sealed record CreateRoomRuleRequest(
    string Prefix,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Join,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Send);

internal sealed record UpdateRoomRuleRequest(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Join,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Send);

internal sealed record RoomRuleListResult(ProjectRef Project, IReadOnlyList<RoomRuleBody> Data);

internal sealed record RoomRuleResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    RoomRuleBody RoomRule);

// Spec 0057: webhooks (read only in the CLI).
internal sealed record WebhookDeliveryBody(string Id, string EventType, string Status, int? ResponseStatus, string? Error, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

internal sealed record WebhookBody(
    string Id,
    string Url,
    IReadOnlyList<string> Events,
    string? Description,
    bool Enabled,
    DateTimeOffset? SecretRotatedAt,
    DateTimeOffset? PreviousSecretExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    WebhookDeliveryBody? LastDelivery,
    string? DisabledReason = null);

internal sealed record WebhookPage(IReadOnlyList<WebhookBody> Data, string? NextCursor);

internal sealed record WebhookListResult(ProjectRef Project, IReadOnlyList<WebhookBody> Data);

// Spec 0058: a webhook's message log, replay and the test send.
internal sealed record WebhookMessageBody(
    string Id,
    string WebhookId,
    string EventId,
    string EventType,
    bool Test,
    string Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    int? ResponseStatus,
    string? Error,
    int? DurationMs,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

internal sealed record WebhookMessagePage(IReadOnlyList<WebhookMessageBody> Data, string? NextCursor);

internal sealed record WebhookMessageListResult(ProjectRef Project, string WebhookId, IReadOnlyList<WebhookMessageBody> Data, bool More);

internal sealed record WebhookMessageResult(ProjectRef Project, WebhookMessageBody Message);

internal sealed record WebhookActionRequest;

internal sealed record RoomRuleDeleteResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Prefix,
    bool Deleted);

// Spec 0055: functions and builds.
internal sealed record LatestBuildBody(string Id, string Status, DateTimeOffset CreatedAt);

// Spec 0060: run limits and the active deployment.
internal sealed record ActiveDeploymentBody(string Id, string BuildId, DateTimeOffset? ActivatedAt);

internal sealed record FunctionBody(string Id, string Name, string Runtime, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, LatestBuildBody? LatestBuild,
    int TimeoutMs = 0, int MemoryMb = 0, int Concurrency = 0, ActiveDeploymentBody? ActiveDeployment = null);

internal sealed record UpdateFunctionRequest(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Runtime,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TimeoutMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MemoryMb,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Concurrency);

internal sealed record DeploymentBody(string Id, string Function, string BuildId, string Runtime, string BaseImage, bool Active, DateTimeOffset CreatedAt,
    DateTimeOffset? ActivatedAt);

internal sealed record DeploymentPage(IReadOnlyList<DeploymentBody> Data, string? NextCursor);

// Spec 0062: a direct call and the run history.
internal sealed record FunctionCallRequestBody(
    string Method,
    string Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Query,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? Headers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Body,
    string BodyEncoding);

internal sealed record FunctionCallResultBody(string? RunId, int? Status, Dictionary<string, string>? Headers, string? Body, string BodyEncoding, long DurationMs,
    bool ColdStart);

internal sealed record RunBody(string Id, string Trigger, string CallerType, string? CallerId, string Method, int Depth, string Outcome, int? Status, long DurationMs,
    bool ColdStart, DateTimeOffset StartedAt, string? ParentRunId = null);

internal sealed record RunPage(IReadOnlyList<RunBody> Data, string? NextCursor);

internal sealed record RunLogBody(DateTimeOffset At, string Stream, string Level, string Message, JsonElement? Fields);

internal sealed record RunDetailBody(string Id, string Trigger, string CallerType, string? CallerId, string Method, int Depth, string Outcome, int? Status,
    long DurationMs, bool ColdStart, DateTimeOffset StartedAt, IReadOnlyList<RunLogBody> Logs, int LogsDropped, bool LogsComplete, string? ParentRunId = null);

internal sealed record SecretBody(string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

internal sealed record SecretPage(IReadOnlyList<SecretBody> Data, string? NextCursor);

/// <summary>The one CLI body that holds a secret value; it is only ever sent, never printed.</summary>
internal sealed record SetSecretRequest(string Name, string Value)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Name = ").Append(Name).Append(", Value = [redacted]");
        return true;
    }
}

internal sealed record FunctionUpdateResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    FunctionBody? Function);

internal sealed record DeployResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    BuildBody? Build,
    DeploymentBody? Deployment,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Skipped,
    long SourceBytes);

internal sealed record DeploymentListResult(ProjectRef Project, string Function, IReadOnlyList<DeploymentBody> Data);

internal sealed record DeploymentResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Function,
    DeploymentBody? Deployment);

internal sealed record DeploymentDeleteResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Function,
    string Deployment,
    bool Deleted);

internal sealed record InvokeResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Function,
    FunctionCallResultBody? Result);

internal sealed record RunListResult(ProjectRef Project, string Function, IReadOnlyList<RunBody> Data);

internal sealed record RunGetResult(ProjectRef Project, string Function, RunDetailBody Run);

internal sealed record SecretSetResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    IReadOnlyList<SecretBody> Data);

internal sealed record SecretListResult(ProjectRef Project, IReadOnlyList<SecretBody> Data);

internal sealed record SecretUnsetResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Name,
    bool Deleted);

// Spec 0064: a function's event and cron triggers.
internal sealed record TriggerLastRunBody(string Id, string Outcome, DateTimeOffset StartedAt);

internal sealed record TriggerBody(
    string Id,
    string Function,
    string Kind,
    IReadOnlyList<string>? Events,
    string? Cron,
    string? TimeZone,
    string? Description,
    bool Enabled,
    DateTimeOffset? NextRunAt,
    long DroppedFirings,
    TriggerLastRunBody? LastRun,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

internal sealed record TriggerList(IReadOnlyList<TriggerBody> Data);

internal sealed record CreateTriggerRequest(
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Events,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cron,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TimeZone,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled);

internal sealed record TriggerListResult(ProjectRef Project, string Function, IReadOnlyList<TriggerBody> Data);

internal sealed record TriggerResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Function,
    TriggerBody? Trigger);

internal sealed record TriggerRemoveResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Function,
    string Trigger,
    bool Removed);

// Spec 0066: where a function deploys from on GitHub.
internal sealed record GitHubLastBuildBody(string Id, string Status, string? GitCommit, DateTimeOffset CreatedAt);

internal sealed record GitHubLinkBody(
    string Function,
    long RepositoryId,
    string Repository,
    string Branch,
    string Folder,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    GitHubLastBuildBody? LastBuild);

internal sealed record SetGitHubLinkRequest(
    string Repository,
    string Branch,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Folder);

internal sealed record GitHubLinkResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Function,
    GitHubLinkBody? Link);

internal sealed record GitHubUnlinkResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Function,
    bool Unlinked);

internal sealed record GitHubDeployResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Function,
    BuildBody? Build,
    DeploymentBody? Deployment);

internal sealed record FunctionPage(IReadOnlyList<FunctionBody> Data, string? NextCursor);

internal sealed record CreateFunctionRequest(string Name, string Runtime);

internal sealed record BuildFailureBody(string Reason, long? ExitCode);

internal sealed record BuildBody(
    string Id,
    string Function,
    string Runtime,
    string BaseImage,
    string? BaseImageId,
    string Status,
    BuildFailureBody? Failure,
    long SourceBytes,
    string SourceSha256,
    int LogLines,
    bool LogTruncated,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    long? DurationMs,
    bool Deploy = false,
    string? DeploymentId = null,
    BuildGitBody? Git = null);

// Spec 0066: where a build from GitHub took its source.
internal sealed record BuildGitBody(string Repository, string Branch, string Commit, DateTimeOffset PushedAt);

internal sealed record BuildPage(IReadOnlyList<BuildBody> Data, string? NextCursor);

internal sealed record BuildLogLine(int Seq, string Stream, string Text, DateTimeOffset At);

internal sealed record BuildLogPage(IReadOnlyList<BuildLogLine> Lines, int NextAfter, bool Done, bool Truncated);

internal sealed record FunctionResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    FunctionBody Function,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Folder,
    IReadOnlyList<string> Files);

internal sealed record FunctionListResult(ProjectRef Project, IReadOnlyList<FunctionBody> Data);

internal sealed record FunctionDeleteResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    string Name,
    bool Deleted);

internal sealed record BuildResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    BuildBody? Build,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Skipped,
    long SourceBytes);

internal sealed record SiteDeploymentBody(string Id, string SiteId, string Site, string? Url, bool Production, string ArchiveFormat, int FileCount, long TotalBytes,
    string? Fallback, DateTimeOffset CreatedAt, string? Kind = null, string? Status = null, BuildFailureBody? Failure = null);

/// <summary>The fields of <c>site.get</c> that <c>orvano sites deploy</c> reads (spec 0082).</summary>
internal sealed record SiteInfoBody(string Name, string? Framework);

internal sealed record SiteDeployResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    SiteDeploymentBody? Deployment,
    string? ProductionUrl,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Skipped,
    long ArchiveBytes);

internal sealed record BuildListResult(ProjectRef Project, string Function, IReadOnlyList<BuildBody> Data);

internal sealed record BuildLogsResult(ProjectRef Project, string Build, IReadOnlyList<BuildLogLine> Lines, bool Done, bool Truncated);

internal sealed record BuildCancelResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    BuildBody? Build);

internal sealed record LoginResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    string Url,
    SessionAccount? Account,
    SessionOrganization? Organization,
    string? Role,
    string? Access,
    SessionTimes? Session,
    bool Saved,
    int SessionsEnded,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Token);

internal sealed record LogoutResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    string? Url,
    bool Revoked,
    bool Removed);

internal sealed record WhoamiResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    string Url,
    string Credential,
    SessionAccount Account,
    SessionOrganization? Organization,
    string? Role,
    string Access,
    SessionTimes Session,
    ProjectRef? Project);

internal sealed record LinkResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    string Url,
    ProjectRef Project,
    string Path);

internal sealed record MigrateNewResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    string Path,
    string Name);

internal sealed record AppliedFile(string File, string MigrationId, long? Version, IReadOnlyList<MigrationWarning> Warnings, bool OutOfOrder);

/// <summary><c>orvano db migrate up</c>'s result; <c>closed_tables</c> are the ones it made that no app user can see (spec 0104, AC-7).</summary>
internal sealed record MigrateUpResult(ProjectRef Project, IReadOnlyList<AppliedFile> Applied, long SchemaVersion, IReadOnlyList<string> ClosedTables);

/// <summary>A file that is not applied yet, with one line per operation (spec 0104, AC-6).</summary>
internal sealed record PendingFile(string File, int Operations, IReadOnlyList<ChangeLine> Changes);

/// <summary>What one operation does, in plain words; <c>sign</c> is <c>+</c>, <c>~</c> or <c>-</c> (spec 0104, AC-4).</summary>
internal sealed record ChangeLine(string Sign, string Text);

internal sealed record FileWarning(string File, int Operation, string Kind, string Target, string Message);

/// <summary>What <c>orvano db migrate up</c> would do: the dry run's document, and <c>error.plan</c> of a run nobody confirmed (spec 0104, AC-6).</summary>
internal sealed record MigrateUpCheckResult(
    bool DryRun,
    ProjectRef Project,
    string Database,
    IReadOnlyList<PendingFile> Pending,
    IReadOnlyList<string> Sql,
    IReadOnlyList<FileWarning> Warnings,
    IReadOnlyList<string> Confirm,
    IReadOnlyList<string> ClosedTables)
{
    /// <summary>Whether the server checked the files; false when they hold too many operations for one plan. A checked change may need no SQL.</summary>
    [JsonIgnore]
    public bool Checked { get; init; }
}

internal sealed record FileStatus(string File, string State, bool OutOfOrder, string? MigrationId, long? Version, DateTimeOffset? AppliedAt);

internal sealed record RemoteOnly(string MigrationId, string? Description, long? Version, DateTimeOffset? AppliedAt);

internal sealed record MigrateStatusResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    ProjectRef Project,
    long SchemaVersion,
    int Pending,
    IReadOnlyList<FileStatus> Migrations,
    IReadOnlyList<RemoteOnly> RemoteOnly);

internal sealed record RowPage(IReadOnlyList<JsonElement> Data, string? NextCursor);

internal sealed record RowCount(long Count);

internal sealed record RowBulkRequest(JsonElement Rows);

internal sealed record RowsResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    IReadOnlyList<JsonElement> Data,
    string? NextCursor);

internal sealed record RowResult(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DryRun,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Row);

internal sealed record RowCountResult(long Count);

/// <summary>Spec 0078, AC-16: <c>orvano skills install|update --json</c>.</summary>
internal sealed record SkillInstallJson(string Root, string Version, IReadOnlyList<string> Agents, IReadOnlyList<SkillFileJson> Files);

/// <summary>One file of <see cref="SkillInstallJson"/>: <c>action</c> in lowercase, <c>reason</c> null unless kept or failed.</summary>
internal sealed record SkillFileJson(string Path, string? Skill, string Action, string? Reason);

/// <summary>
/// Every type the CLI reads or writes as JSON, through source generation (Native AOT has no reflection based JSON).
/// Names are <c>snake_case</c> like the API's.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DictionaryKeyPolicy = JsonKnownNamingPolicy.Unspecified,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SetupStatus))]
[JsonSerializable(typeof(CliLoginStartRequest))]
[JsonSerializable(typeof(CliLoginStart))]
[JsonSerializable(typeof(CliLoginExchangeRequest))]
[JsonSerializable(typeof(CliLoginToken))]
[JsonSerializable(typeof(SessionBody))]
[JsonSerializable(typeof(InitCreateProjectRequest))]
[JsonSerializable(typeof(ProjectPage))]
[JsonSerializable(typeof(MigrationPage))]
[JsonSerializable(typeof(MigrationBody))]
[JsonSerializable(typeof(PlanMigrationRequest))]
[JsonSerializable(typeof(ApplyMigrationRequest))]
[JsonSerializable(typeof(SchemaBody))]
[JsonSerializable(typeof(DbTypes))]
[JsonSerializable(typeof(SkillInstallJson))]
[JsonSerializable(typeof(DryRunEnvelope))]
[JsonSerializable(typeof(ApiProblem))]
[JsonSerializable(typeof(CredentialsFile))]
[JsonSerializable(typeof(LinkFile))]
[JsonSerializable(typeof(MigrationFileBody))]
[JsonSerializable(typeof(ErrorOutput))]
[JsonSerializable(typeof(DevicePrompt))]
[JsonSerializable(typeof(LoginResult))]
[JsonSerializable(typeof(LogoutResult))]
[JsonSerializable(typeof(WhoamiResult))]
[JsonSerializable(typeof(LinkResult))]
[JsonSerializable(typeof(MigrateNewResult))]
[JsonSerializable(typeof(MigrateUpResult))]
[JsonSerializable(typeof(MigrateUpCheckResult))]
[JsonSerializable(typeof(MigrateStatusResult))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(RowPage))]
[JsonSerializable(typeof(RowCount))]
[JsonSerializable(typeof(RowBulkRequest))]
[JsonSerializable(typeof(RowsResult))]
[JsonSerializable(typeof(RowResult))]
[JsonSerializable(typeof(RowCountResult))]
[JsonSerializable(typeof(CurrentAgentTokenBody))]
[JsonSerializable(typeof(AgentTokenPage))]
[JsonSerializable(typeof(NewAgentTokenBody))]
[JsonSerializable(typeof(CreateAgentTokenRequest))]
[JsonSerializable(typeof(AgentLoginResult))]
[JsonSerializable(typeof(AgentWhoamiResult))]
[JsonSerializable(typeof(AgentTokenListResult))]
[JsonSerializable(typeof(AgentTokenCreateResult))]
[JsonSerializable(typeof(McpDryRunResult))]
[JsonSerializable(typeof(AgentTokenRevokeResult))]
[JsonSerializable(typeof(RoomRuleBody))]
[JsonSerializable(typeof(RoomRulePage))]
[JsonSerializable(typeof(CreateRoomRuleRequest))]
[JsonSerializable(typeof(UpdateRoomRuleRequest))]
[JsonSerializable(typeof(RoomRuleListResult))]
[JsonSerializable(typeof(RoomRuleResult))]
[JsonSerializable(typeof(RoomRuleDeleteResult))]
[JsonSerializable(typeof(WebhookPage))]
[JsonSerializable(typeof(WebhookListResult))]
[JsonSerializable(typeof(WebhookMessagePage))]
[JsonSerializable(typeof(WebhookMessageListResult))]
[JsonSerializable(typeof(WebhookMessageResult))]
[JsonSerializable(typeof(WebhookActionRequest))]
[JsonSerializable(typeof(FunctionBody))]
[JsonSerializable(typeof(FunctionPage))]
[JsonSerializable(typeof(CreateFunctionRequest))]
[JsonSerializable(typeof(BuildBody))]
[JsonSerializable(typeof(BuildPage))]
[JsonSerializable(typeof(BuildLogPage))]
[JsonSerializable(typeof(FunctionResult))]
[JsonSerializable(typeof(FunctionListResult))]
[JsonSerializable(typeof(FunctionDeleteResult))]
[JsonSerializable(typeof(SiteDeploymentBody))]
[JsonSerializable(typeof(SiteInfoBody))]
[JsonSerializable(typeof(SiteDeployResult))]
[JsonSerializable(typeof(DeleteApprovalRequestBody))]
[JsonSerializable(typeof(DeleteRequestAnswerBody))]
[JsonSerializable(typeof(BuildResult))]
[JsonSerializable(typeof(BuildListResult))]
[JsonSerializable(typeof(BuildLogsResult))]
[JsonSerializable(typeof(BuildCancelResult))]
[JsonSerializable(typeof(UpdateFunctionRequest))]
[JsonSerializable(typeof(DeploymentBody))]
[JsonSerializable(typeof(DeploymentPage))]
[JsonSerializable(typeof(SecretBody))]
[JsonSerializable(typeof(SecretPage))]
[JsonSerializable(typeof(SetSecretRequest))]
[JsonSerializable(typeof(FunctionUpdateResult))]
[JsonSerializable(typeof(DeployResult))]
[JsonSerializable(typeof(DeploymentListResult))]
[JsonSerializable(typeof(FunctionCallRequestBody))]
[JsonSerializable(typeof(FunctionCallResultBody))]
[JsonSerializable(typeof(RunPage))]
[JsonSerializable(typeof(RunDetailBody))]
[JsonSerializable(typeof(InvokeResult))]
[JsonSerializable(typeof(RunListResult))]
[JsonSerializable(typeof(RunGetResult))]
[JsonSerializable(typeof(DeploymentResult))]
[JsonSerializable(typeof(DeploymentDeleteResult))]
[JsonSerializable(typeof(SecretSetResult))]
[JsonSerializable(typeof(SecretListResult))]
[JsonSerializable(typeof(SecretUnsetResult))]
[JsonSerializable(typeof(GitHubLinkBody))]
[JsonSerializable(typeof(SetGitHubLinkRequest))]
[JsonSerializable(typeof(GitHubLinkResult))]
[JsonSerializable(typeof(GitHubUnlinkResult))]
[JsonSerializable(typeof(GitHubDeployResult))]
[JsonSerializable(typeof(TriggerBody))]
[JsonSerializable(typeof(TriggerList))]
[JsonSerializable(typeof(CreateTriggerRequest))]
[JsonSerializable(typeof(TriggerListResult))]
[JsonSerializable(typeof(TriggerResult))]
[JsonSerializable(typeof(TriggerRemoveResult))]
internal sealed partial class CliJsonContext : JsonSerializerContext
{
    private static readonly Lazy<JsonSerializerOptions> Strict = new(CreateStrict);

    /// <summary>
    /// The same type info for reading an API's answer: null, or nothing, where the CLI counts on a text, a list or an
    /// object is a <see cref="JsonException"/> and not a null that fails later. A nullable field, a number or a field
    /// with a default may be left out, so a server of another version is still read.
    /// </summary>
    public static JsonTypeInfo<T> Checked<T>(JsonTypeInfo<T> typeInfo) =>
        typeInfo.OriginatingResolver is CliJsonContext ? (JsonTypeInfo<T>)Strict.Value.GetTypeInfo(typeof(T)) : typeInfo;

    private static JsonSerializerOptions CreateStrict() => new(Default.Options)
    {
        RespectNullableAnnotations = true,
        TypeInfoResolver = Default.WithAddedModifier(Require),
    };

    private static void Require(JsonTypeInfo type)
    {
        foreach (var property in type.Kind == JsonTypeInfoKind.Object ? type.Properties : [])
        {
            property.IsRequired |= !property.PropertyType.IsValueType && property.AssociatedParameter is { IsNullable: false, HasDefaultValue: false };
        }
    }
}

/// <summary>An answer with no body (<c>204</c>).</summary>
internal sealed record NoContent
{
    public static NoContent Value { get; } = new();
}
