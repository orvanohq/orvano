using System.Net;
using Orvano.Contracts;
using Orvano.Modules.Auth.UserSessions.Tokens;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions.Identify;

/// <summary>
/// The end user access token's <see cref="ICredentialCheck"/> (spec 0042, "Credential checks"): the same
/// <see cref="AccessTokenCheck"/> the REST stage runs, against the socket's project. A token of another project is
/// refused with <c>auth.token_invalid</c>, as its project is part of the token.
/// </summary>
internal sealed class UserCredentialCheck(AccessTokenCheck check, TimeProvider time) : ICredentialCheck
{
    /// <summary>A three part JWT: anything that is not an <c>ork_</c>, <c>ora_</c> or <c>orl_</c> token and has two dots.</summary>
    public bool Owns(string credential) =>
        !string.IsNullOrEmpty(credential)
        && !credential.StartsWith("ork_", StringComparison.Ordinal) && !credential.StartsWith("ora_", StringComparison.Ordinal)
        && !credential.StartsWith("orl_", StringComparison.Ordinal) && !credential.StartsWith("orf_", StringComparison.Ordinal)
        && credential.Count(c => c == '.') == 2;

    /// <inheritdoc />
    public bool OwnsOn(string credential, ProjectId projectId) =>
        Owns(credential) && AccessTokenReader.TryParse(credential, time.GetUtcNow(), out var claims) && claims.ProjectId == projectId;

    public async Task<CredentialCheckResult> CheckAsync(string credential, ProjectId projectId, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        var outcome = await check.CheckAsync(credential, clientIp, cancellationToken).ConfigureAwait(false);
        if (outcome.Token is not { } token)
        {
            return CredentialCheckResult.Refused(outcome.Error!.Code, outcome.Detail!, Orvano.Infrastructure.Api.Access.CredentialRetry.Of(outcome.Headers));
        }

        var claims = token.Claims;
        if (claims.ProjectId != projectId)
        {
            return CredentialCheckResult.Refused(Orvano.Infrastructure.Api.Access.CredentialErrors.TokenInvalid.Code, "This access token belongs to another project.", null);
        }

        return CredentialCheckResult.Passed(new CheckedCredential(
            new Actor(ActorType.User, claims.UserId.Value, null), token.Project.OrganizationId, claims.ProjectId,
            claims.UserId, claims.SessionId, claims.KeyId, token.Labels, [], token.ExpiresAt));
    }
}
