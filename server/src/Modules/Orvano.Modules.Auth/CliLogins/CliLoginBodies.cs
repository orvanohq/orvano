using System.ComponentModel.DataAnnotations;
using Orvano.Modules.Auth.Sessions;

namespace Orvano.Modules.Auth.CliLogins;

/// <summary>A CLI sign in request, sent by <c>orvano login</c>.</summary>
internal sealed class CliLoginStartRequest
{
    /// <summary>
    /// A name for this CLI, shown in the console when you approve it and on the session afterwards, such as
    /// <c>orvano CLI on mbp</c>. 1 to 100 characters after trimming, with no control or bidi override characters.
    /// </summary>
    [Required]
    public required string ClientName { get; init; }
}

/// <summary>The CLI's poll for its token.</summary>
internal sealed class CliLoginExchangeRequest
{
    /// <summary>The <c>device_code</c> the start answered.</summary>
    [Required]
    public required string DeviceCode { get; init; }
}

/// <summary>A started CLI sign in: the codes, where to approve it, and how to poll.</summary>
/// <param name="DeviceCode">The secret the CLI polls with. Keep it to yourself; never show it.</param>
/// <param name="UserCode">The code to type in the console, shown <c>XXXX-XXXX</c>.</param>
/// <param name="VerificationUrl">The console page where a signed in person types the code and approves it.</param>
/// <param name="ExpiresAt">When the request stops working.</param>
/// <param name="ExpiresIn">Seconds until <paramref name="ExpiresAt"/>.</param>
/// <param name="Interval">Seconds to wait between polls of <c>cli_login.exchange</c>.</param>
internal sealed record CliLoginStartBody(string DeviceCode, string UserCode, string VerificationUrl, DateTimeOffset ExpiresAt, int ExpiresIn, int Interval);

/// <summary>A CLI sign in request, as the console shows it before and after its decision.</summary>
/// <param name="UserCode">The code, formatted <c>XXXX-XXXX</c>.</param>
/// <param name="ClientName">The name the CLI sent. Chosen by whoever started the request, so it proves nothing.</param>
/// <param name="ClientIp">The address the request came from, or <see langword="null"/> when unknown.</param>
/// <param name="ApproverIp">Your own address as this server sees it, to compare with <paramref name="ClientIp"/>.</param>
/// <param name="CreatedAt">When the request started.</param>
/// <param name="ExpiresAt">When it stops working.</param>
/// <param name="Status"><c>pending</c>, <c>approved</c> or <c>denied</c>.</param>
internal sealed record CliLoginRequestBody(string UserCode, string ClientName, string? ClientIp, string? ApproverIp, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string Status);

/// <summary>The CLI's token and its session, answered once by an approved exchange.</summary>
/// <param name="Token">The CLI login token, <c>orl_</c> and 48 characters. Shown once. <see langword="null"/> in a dry run.</param>
/// <param name="SessionsEnded">How many of the account's CLI logins the cap ended to make room.</param>
/// <param name="EndedClientNames">The client names of those CLI logins.</param>
/// <param name="Session">The CLI login's times; <c>kind</c> is <c>cli</c>.</param>
/// <param name="Account">The account the CLI acts as.</param>
/// <param name="Organization">The account's organization, or <see langword="null"/>.</param>
/// <param name="Role">The account's role, or <see langword="null"/> with no organization.</param>
/// <param name="Access"><c>member</c>, <c>pending</c> or <c>none</c>.</param>
/// <param name="CsrfToken">Always <see langword="null"/>: a CLI login sends no cookie, so it needs no CSRF token.</param>
internal sealed record CliLoginTokenBody(
    string? Token,
    int SessionsEnded,
    IReadOnlyList<string> EndedClientNames,
    SessionTimes Session,
    SessionAccount Account,
    SessionOrganization? Organization,
    string? Role,
    string Access,
    string? CsrfToken);
