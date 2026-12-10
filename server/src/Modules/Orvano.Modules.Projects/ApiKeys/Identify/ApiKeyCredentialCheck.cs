using System.Net;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.ApiKeys.Identify;

/// <summary>
/// The server key's <see cref="ICredentialCheck"/> (spec 0042, "Credential checks"): the same <see cref="ApiKeyCheck"/>
/// the REST stage runs; a key of another project is refused with <c>project.mismatch</c>.
/// </summary>
internal sealed class ApiKeyCredentialCheck(ApiKeyCheck check) : ICredentialCheck
{
    public bool Owns(string credential) => credential.StartsWith(ApiKeySecret.Prefix, StringComparison.Ordinal);

    public async Task<CredentialCheckResult> CheckAsync(string credential, ProjectId projectId, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        var outcome = await check.CheckAsync(credential, clientIp, cancellationToken).ConfigureAwait(false);
        if (outcome.Key is not { } key)
        {
            return CredentialCheckResult.Refused(outcome.Error!.Code, outcome.Detail!, CredentialRetry.Of(outcome.Headers));
        }

        if (key.ProjectId != projectId)
        {
            return CredentialCheckResult.Refused(CredentialErrors.ProjectMismatch.Code, "This key belongs to another project.");
        }

        return CredentialCheckResult.Passed(new CheckedCredential(
            new Actor(ActorType.ApiKey, key.Id.Value, key.Name), key.OrganizationId, key.ProjectId,
            null, null, null, [], [.. key.Scopes], key.ExpiresAt));
    }
}
