using System.Globalization;
using System.Net;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.CallKeys;

/// <summary>The outcome of reading a function key: the key, or the refusal to answer.</summary>
internal sealed record FunctionKeyOutcome(FunctionKey? Key, ErrorDefinition? Error, string? Detail);

/// <summary>
/// The one check of a function key (spec 0062, AC-7), shared by <see cref="FunctionKeyIdentifyStage"/>, the <c>/fn</c> route
/// and the realtime socket through <see cref="FunctionKeyCredentialCheck"/>. It reads nothing.
/// </summary>
internal sealed class FunctionKeyCheck(IKeyedHash hash, FunctionsMetrics metrics, TimeProvider time)
{
    public FunctionKeyOutcome Check(string credential)
    {
        var refusal = FunctionKey.TryRead(credential, hash, time.GetUtcNow(), out var key);
        switch (refusal)
        {
            case null:
                return new FunctionKeyOutcome(key, null, null);
            case FunctionKeyRefusal.Expired:
                metrics.KeyRejected("expired");
                return new FunctionKeyOutcome(null, FunctionsErrors.FunctionKeyExpired,
                    $"The function key expired at {key!.ExpiresAt.ToString("O", CultureInfo.InvariantCulture)}.");
            default:
                metrics.KeyRejected("invalid");
                return new FunctionKeyOutcome(null, FunctionsErrors.FunctionKeyInvalid, "The function key is not one Orvano issued, or the master key changed since.");
        }
    }

    /// <summary>The checked credential a key gives: actor <c>function</c>, every scope but <c>auth.forward_client_ip</c>.</summary>
    public static CheckedCredential Credential(FunctionKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new CheckedCredential(new Actor(ActorType.Function, key.FunctionId.Value, key.FunctionName), key.OrganizationId, key.ProjectId, null, null, null, [],
            FunctionKey.Scopes, key.ExpiresAt);
    }
}

/// <summary><see cref="ICredentialCheck"/> for function keys: owns every bearer that starts <c>orf_</c>.</summary>
internal sealed class FunctionKeyCredentialCheck(FunctionKeyCheck check) : ICredentialCheck
{
    public bool Owns(string credential) => credential.StartsWith(FunctionKey.Prefix, StringComparison.Ordinal);

    public Task<CredentialCheckResult> CheckAsync(string credential, ProjectId projectId, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        var outcome = check.Check(credential);
        if (outcome.Key is not { } key)
        {
            return Task.FromResult(CredentialCheckResult.Refused(outcome.Error!.Code, outcome.Detail!));
        }

        return Task.FromResult(key.ProjectId != projectId
            ? CredentialCheckResult.Refused(CredentialErrors.ProjectMismatch.Code, "This function key belongs to another project.")
            : CredentialCheckResult.Passed(FunctionKeyCheck.Credential(key)));
    }
}
