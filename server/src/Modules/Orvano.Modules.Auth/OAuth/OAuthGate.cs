using System.Net;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Auth.Security;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>
/// The one place every Google and Apple start passes after validation and before its transaction (spec 0022, AC-4;
/// spec 0026, AC-8): it counts <c>oauth_start_per_ip</c>, answering <c>429</c> <c>auth.rate_limited</c> with
/// <c>Retry-After</c> before any write.
/// </summary>
internal sealed class OAuthGate(AuthLimiter limiter)
{
    /// <summary>A problem to answer instead of starting, or <see langword="null"/> to go on. Every provider shares the limit.</summary>
    public ValueTask<ProblemResult?> CheckAsync(ProjectId projectId, string provider, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(provider);
        return limiter.CheckAsync(projectId, AuthLimitNames.OAuthStartPerIp, null, clientIp, null, cancellationToken);
    }
}
