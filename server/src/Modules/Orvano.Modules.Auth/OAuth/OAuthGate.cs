using System.Diagnostics.CodeAnalysis;
using System.Net;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>
/// The one place every Google and Apple start passes after validation and before its transaction (spec 0022, AC-4),
/// beside spec 0021's <c>SignInEmailGate</c>. Today it allows every call; feature 27 adds its per address limits here,
/// answering <c>429</c> with <c>Retry-After</c> before any write.
/// </summary>
internal sealed class OAuthGate
{
    /// <summary>A problem to answer instead of starting, or <see langword="null"/> to go on.</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Feature 27 gives the gate state; callers keep one instance.")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "The inputs feature 27's limits key on.")]
    public ValueTask<ProblemResult?> CheckAsync(ProjectId projectId, string provider, IPAddress? clientIp, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ProblemResult?>(null);
}
