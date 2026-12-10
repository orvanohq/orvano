using System.Net;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.AgentTokens.Identify;

/// <summary>
/// The agent token's <see cref="ICredentialCheck"/> (spec 0042, "Credential checks"): the same
/// <see cref="AgentTokenCheck"/> the REST stage runs, issuer membership included; a token of another project is refused
/// with <c>project.mismatch</c>. A dry run only token may connect, since realtime changes nothing.
/// </summary>
internal sealed class AgentCredentialCheck(AgentTokenCheck check) : ICredentialCheck
{
    public bool Owns(string credential) => credential.StartsWith(AgentTokenSecret.Prefix, StringComparison.Ordinal);

    public async Task<CredentialCheckResult> CheckAsync(string credential, ProjectId projectId, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        var outcome = await check.CheckAsync(credential, clientIp, cancellationToken).ConfigureAwait(false);
        if (outcome.Token is not { Token: var token })
        {
            return CredentialCheckResult.Refused(outcome.Error!.Code, outcome.Detail!, CredentialRetry.Of(outcome.Headers));
        }

        if (token.ProjectId != projectId)
        {
            return CredentialCheckResult.Refused(CredentialErrors.ProjectMismatch.Code, "This agent token belongs to another project.");
        }

        return CredentialCheckResult.Passed(new CheckedCredential(
            new Actor(ActorType.Agent, token.Id.Value, token.Name), token.OrganizationId, token.ProjectId,
            null, null, null, [], [.. token.Scopes], token.ExpiresAt));
    }
}
