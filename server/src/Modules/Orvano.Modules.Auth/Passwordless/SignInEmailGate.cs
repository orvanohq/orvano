using System.Diagnostics.CodeAnalysis;
using System.Net;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Passwordless;

/// <summary>
/// The one place every magic link and passcode send passes before its transaction (spec 0021, "Gate"). Today it allows
/// every call: the 60 second resend rule lives in the send's upsert, because it needs the token row. Feature 27 adds
/// its per address and per email limits here, answering <c>429</c> with <c>Retry-After</c> before any write.
/// </summary>
internal sealed class SignInEmailGate
{
    /// <summary>A problem to answer instead of sending, or <see langword="null"/> to go on.</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Feature 27 gives the gate state; callers keep one instance.")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "The inputs feature 27's limits key on.")]
    public ValueTask<ProblemResult?> CheckAsync(ProjectId projectId, string emailNormalized, string kind, IPAddress? clientIp, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ProblemResult?>(null);
}
