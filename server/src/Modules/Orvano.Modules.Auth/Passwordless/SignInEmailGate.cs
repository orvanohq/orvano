using System.Net;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Auth.Security;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Passwordless;

/// <summary>
/// The one place every auth email send passes before its transaction (spec 0021, "Gate"; spec 0026, AC-7): the magic
/// link and passcode sends, the password recovery and the verification resend. It counts <c>email_per_ip</c> and then
/// <c>email_per_email</c>, answering <c>429</c> <c>auth.rate_limited</c> with <c>Retry-After</c> before any write. The
/// 60 second resend rule still lives in each send's upsert, because it needs the token row.
/// </summary>
internal sealed class SignInEmailGate(AuthLimiter limiter)
{
    /// <summary>A problem to answer instead of sending, or <see langword="null"/> to go on. <paramref name="kind"/> names the send, for nothing but the caller's reading.</summary>
    public ValueTask<ProblemResult?> CheckAsync(ProjectId projectId, string emailNormalized, string kind, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        return limiter.CheckAsync(projectId, AuthLimitNames.EmailPerIp, AuthLimitNames.EmailPerEmail, clientIp, emailNormalized, cancellationToken);
    }
}
