using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Auth.Passwords;

/// <summary>
/// The one check every writer of a new password calls, console or end user (spec 0018, "Password policy"): the length
/// and email rules of <see cref="PasswordRules"/> first (no outside call), then, when they pass, the breached password
/// check, which fails open. Writers call it before hashing and outside any transaction. Spec 0026: an end user writer
/// passes its project's minimum and breach switch; a console writer passes 12 and <see langword="true"/> (the instance
/// switch, <c>Auth:BreachedPasswords:Enabled</c>, still applies inside the check).
/// </summary>
internal sealed class PasswordPolicy(IBreachedPasswordCheck breaches, AuthMetrics metrics)
{
    /// <summary>Why the new password is refused, or <see langword="null"/> when it may be hashed.</summary>
    /// <param name="password">The new password as typed.</param>
    /// <param name="email">The email it must not equal, or <see langword="null"/>.</param>
    /// <param name="minLength"><see cref="PasswordRules.ConsoleMinLength"/>, or the project's <c>password_min_length</c>.</param>
    /// <param name="checkBreaches">Whether to run the breached password check: the project's <c>breached_password_check</c>, or <see langword="true"/> for the console.</param>
    /// <param name="cancellationToken">Stops the check.</param>
    public async Task<PasswordRefusal?> CheckAsync(SecretValue password, string? email, int minLength, bool checkBreaches, CancellationToken cancellationToken)
    {
        if (PasswordRules.Evaluate(password, email, minLength) is { } refusal)
        {
            return refusal;
        }

        if (!checkBreaches)
        {
            metrics.BreachCheck("off");
            return null;
        }

        // The reason never says how often the password was seen.
        return await breaches.CheckAsync(PasswordRules.Normalize(password), cancellationToken).ConfigureAwait(false) == BreachResult.Breached
            ? new PasswordRefusal("breached", "This password appears in a known data breach, so it is easy to guess. Choose another one.")
            : null;
    }
}
