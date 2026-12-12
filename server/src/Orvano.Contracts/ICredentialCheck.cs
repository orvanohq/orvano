using System.Net;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Checks one bearer credential outside an HTTP request (spec 0042, "Credential checks"): the realtime socket's
/// <c>auth</c> message and its rechecks. Each module that owns a credential kind registers one, and its identify stage
/// runs the very same checks, so the socket and the REST API can never disagree.
/// </summary>
public interface ICredentialCheck
{
    /// <summary>Whether this check owns the credential's kind (by its prefix, or its shape for an access token).</summary>
    /// <param name="credential">The bearer text.</param>
    bool Owns(string credential);

    /// <summary>
    /// Whether this check owns <paramref name="credential"/> on the <c>/fn</c> route of <paramref name="projectId"/> (spec 0062,
    /// AC-3), where a bearer a check does not own reaches the function untouched. Reads nothing. By default the same as
    /// <see cref="Owns"/>; the access token check narrows it to tokens of Orvano's shape for that project, so a third party's JWT
    /// sent to a webhook function is not read.
    /// </summary>
    /// <param name="credential">The bearer token.</param>
    /// <param name="projectId">The project in the path.</param>
    bool OwnsOn(string credential, ProjectId projectId) => Owns(credential);

    /// <summary>Checks the credential for one project, counting a refused lookup against the client address.</summary>
    /// <param name="credential">The bearer text.</param>
    /// <param name="projectId">The project the connection belongs to.</param>
    /// <param name="clientIp">The client address, for the rejection limiter.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    Task<CredentialCheckResult> CheckAsync(string credential, ProjectId projectId, IPAddress? clientIp, CancellationToken cancellationToken);
}

/// <summary>The answer of a credential check: the caller, or the refusal a REST request would get.</summary>
/// <param name="Credential">The checked caller, or null when refused.</param>
/// <param name="RefusalCode">The refusal's error code, such as <c>auth.session_ended</c>.</param>
/// <param name="RefusalDetail">The refusal's detail text.</param>
/// <param name="RetryAfter">For a limited lookup, when to try again.</param>
public sealed record CredentialCheckResult(CheckedCredential? Credential, string? RefusalCode, string? RefusalDetail, TimeSpan? RetryAfter)
{
    /// <summary>A passed check.</summary>
    public static CredentialCheckResult Passed(CheckedCredential credential) => new(credential, null, null, null);

    /// <summary>A refused check.</summary>
    public static CredentialCheckResult Refused(string code, string detail, TimeSpan? retryAfter = null) => new(null, code, detail, retryAfter);
}

/// <summary>A caller a credential check passed.</summary>
/// <param name="Actor">The caller: a user, a key or an agent token, with its ID.</param>
/// <param name="OrganizationId">The organization of the credential's project.</param>
/// <param name="ProjectId">The credential's project.</param>
/// <param name="UserId">The end user, for an access token.</param>
/// <param name="SessionId">The end user's session, for an access token.</param>
/// <param name="SigningKeyId">The key that signed an access token.</param>
/// <param name="Labels">The user's labels, read fresh with the session.</param>
/// <param name="Scopes">The credential's full scope list (empty for a user).</param>
/// <param name="ExpiresAt">When the credential stops being valid, or null when it never does.</param>
public sealed record CheckedCredential(
    Actor Actor,
    OrganizationId OrganizationId,
    ProjectId ProjectId,
    UserId? UserId,
    UserSessionId? SessionId,
    SigningKeyId? SigningKeyId,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Scopes,
    DateTimeOffset? ExpiresAt);
