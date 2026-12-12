using System.Text.Json.Serialization;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.AuthEmails;

/// <summary>
/// The payload of <c>email.send_auth</c> (spec 0017, "Contracts seam"). The link or code is only in
/// <see cref="Sealed"/>: <c>ISecretProtector</c> output under the project's data key, base64, which only the project's
/// key opens. The sanctioned exception to "a job payload is never a secret".
/// </summary>
/// <param name="EmailId">The email's ID, made by the seam; also the sealed value's context.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="Kind">The wire name of the kind.</param>
/// <param name="To">The recipient.</param>
/// <param name="UserId">The end user, when the caller named one.</param>
/// <param name="RequestedAt">When the caller queued it; the row's <c>created_at</c>.</param>
/// <param name="ExpiresAt">When the link or code stops working; retries stop then.</param>
/// <param name="Sealed">The protected <c>{"link": …, "code": …}</c>, base64.</param>
internal sealed record SendAuthEmailPayload(EmailId EmailId, ProjectId ProjectId, string Kind, string To, UserId? UserId, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt, string Sealed);

/// <summary>The link or code of one auth email, before it is sealed and after it is opened.</summary>
/// <param name="Link">The link, for every kind but the passcode.</param>
/// <param name="Code">The code, for the passcode only.</param>
internal sealed record SealedVariables(string? Link, string? Code);

/// <summary>
/// The payload of <c>email.send_account</c> (spec 0024, "Contracts seam"). The link is only in <see cref="Sealed"/>:
/// <c>ISecretProtector</c> output under the instance's data key, base64. The template values ride along, so the job
/// reads nothing from Auth or Projects to render.
/// </summary>
/// <param name="EmailId">The email's ID, made by the seam; also the sealed value's context.</param>
/// <param name="Kind">The wire name of the kind: <c>invitation</c>, <c>password_reset</c> or <c>webhook_disabled</c>.</param>
/// <param name="To">The recipient.</param>
/// <param name="AccountId">The account a reset is for.</param>
/// <param name="InvitationId">The invitation an invite is for.</param>
/// <param name="OrganizationName">The organization's name.</param>
/// <param name="InviterName">Who invited, or <see langword="null"/>.</param>
/// <param name="Role">The invited role's wire name.</param>
/// <param name="RequestedAt">When the caller queued it; the row's <c>created_at</c>.</param>
/// <param name="ExpiresAt">When the link stops working; retries stop then.</param>
/// <param name="Sealed">The protected <c>{"link": …}</c>, base64.</param>
/// <param name="Webhook">What a webhook notice names (spec 0058).</param>
internal sealed record SendAccountEmailPayload(
    EmailId EmailId,
    string Kind,
    string To,
    AccountId? AccountId,
    InvitationId? InvitationId,
    string OrganizationName,
    string? InviterName,
    string? Role,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    string Sealed,
    WebhookNoticePayload? Webhook = null);

/// <summary>The values of a webhook notice (spec 0058, AC-14).</summary>
/// <param name="ProjectName">The project's name.</param>
/// <param name="Url">The URL with its query redacted.</param>
/// <param name="FailingSince">Since when it failed.</param>
/// <param name="LastError">The last error code, or null.</param>
internal sealed record WebhookNoticePayload(string ProjectName, string Url, DateTimeOffset FailingSince, string? LastError);

/// <summary>The link of one account email, before it is sealed and after it is opened.</summary>
/// <param name="Link">The link.</param>
internal sealed record SealedLink(string Link);

/// <summary>The payload of <c>email.forget_project</c>.</summary>
/// <param name="ProjectId">The deleted project.</param>
internal sealed record EmailProjectRef(ProjectId ProjectId);

/// <summary>The payload of <c>email.expand_send</c> (spec 0054): IDs only.</summary>
/// <param name="SendId">The send to fan out.</param>
/// <param name="ProjectId">Its project.</param>
internal sealed record ExpandSendPayload(EmailSendId SendId, ProjectId ProjectId);

/// <summary>The payload of <c>email.send_message</c> (spec 0054): IDs only; the job reads the rest under its row lock.</summary>
/// <param name="EmailId">The message row.</param>
/// <param name="ProjectId">Its project.</param>
/// <param name="SendId">Its send.</param>
internal sealed record SendMessagePayload(EmailId EmailId, ProjectId ProjectId, EmailSendId SendId);

/// <summary>The JSON metadata of the Email module's job payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(SendAuthEmailPayload))]
[JsonSerializable(typeof(SealedVariables))]
[JsonSerializable(typeof(SendAccountEmailPayload))]
[JsonSerializable(typeof(SealedLink))]
[JsonSerializable(typeof(EmailProjectRef))]
[JsonSerializable(typeof(ExpandSendPayload))]
[JsonSerializable(typeof(SendMessagePayload))]
[JsonSerializable(typeof(NoPayload))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class EmailJsonContext : JsonSerializerContext;

/// <summary>The Email module's job kinds (spec 0017).</summary>
internal static class EmailJobs
{
    /// <summary>The <c>ISecretProtector</c> purpose of the sealed link or code.</summary>
    public const string VariablesPurpose = "email.auth.variables";

    /// <summary>The <c>ISecretProtector</c> purpose of an account email's sealed link (spec 0024).</summary>
    public const string AccountVariablesPurpose = "email.account.variables";

    /// <summary>Daily at 03:50 UTC.</summary>
    public const string TrimCron = "50 3 * * *";

    /// <summary>
    /// <c>email.send_auth</c>: 100 tries, so <c>Email:Send:MaxAttempts</c> and the expiry, not the queue, decide when to
    /// stop; the five minute timeout covers one SMTP conversation and two short transactions.
    /// </summary>
    public static readonly JobDefinition<SendAuthEmailPayload> SendAuth =
        new("email.send_auth", EmailJsonContext.Default.SendAuthEmailPayload, new JobOptions { MaxAttempts = 100, Timeout = TimeSpan.FromMinutes(5) });

    /// <summary><c>email.send_account</c> (spec 0024): the same limits as <see cref="SendAuth"/>, with no project.</summary>
    public static readonly JobDefinition<SendAccountEmailPayload> SendAccount =
        new("email.send_account", EmailJsonContext.Default.SendAccountEmailPayload, new JobOptions { MaxAttempts = 100, Timeout = TimeSpan.FromMinutes(5) });

    /// <summary>
    /// <c>email.expand_send</c> (spec 0054, AC-14): one run handles every batch of a send, so 30 minutes; 20 tries, and
    /// the last one marks the send expanded with its error.
    /// </summary>
    public static readonly JobDefinition<ExpandSendPayload> ExpandSend =
        new("email.expand_send", EmailJsonContext.Default.ExpandSendPayload, new JobOptions { MaxAttempts = 20, Timeout = TimeSpan.FromMinutes(30) });

    /// <summary>
    /// <c>email.send_message</c> (spec 0054, AC-15): the same limits as <see cref="SendAuth"/>, and at most
    /// <see cref="SendMessageConcurrency"/> at once per process, so a large send never takes every worker from auth emails.
    /// </summary>
    public static readonly JobDefinition<SendMessagePayload> SendMessage =
        new("email.send_message", EmailJsonContext.Default.SendMessagePayload,
            new JobOptions { MaxAttempts = 100, Timeout = TimeSpan.FromMinutes(5), MaxConcurrency = SendMessageConcurrency });

    /// <summary>The most send messages one process runs at once; below the default <c>Jobs:Concurrency</c> of 8.</summary>
    public const int SendMessageConcurrency = 4;

    public static readonly JobDefinition<EmailProjectRef> ForgetProject =
        new("email.forget_project", EmailJsonContext.Default.EmailProjectRef, new JobOptions());

    public static readonly JobDefinition<NoPayload> TrimMessages =
        new("email.messages.trim", EmailJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>
/// The waits between SMTP attempts of one auth email (spec 0017, AC-14): 15 seconds, 1, 2, 5, then every 10 minutes,
/// by the number of attempts already made.
/// </summary>
internal static class RetryPlan
{
    private static readonly TimeSpan[] Steps =
        [TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)];

    /// <summary>The wait after the <paramref name="attempts"/>th failed attempt (1 for the first).</summary>
    public static TimeSpan After(int attempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        return Steps[Math.Min(attempts, Steps.Length) - 1];
    }
}
