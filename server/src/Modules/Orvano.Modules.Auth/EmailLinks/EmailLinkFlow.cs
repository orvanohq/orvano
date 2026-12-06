using System.Globalization;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Auth.EmailLinks;

/// <summary>The answers the emailed link flows share (spec 0018).</summary>
internal static class EmailLinkFlow
{
    /// <summary>The <c>400</c> for a refused <c>redirect_url</c>.</summary>
    public static ProblemResult LinkRefused(LinkRefusal refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "redirect_url", refusal.Code, refusal.Reason));
    }

    /// <summary>The <c>409</c> when the instance has no SMTP settings.</summary>
    public static ProblemResult NotConfigured() =>
        AuthErrors.EmailNotConfigured.Problem("This instance has no SMTP settings, so it cannot send the email.");

    /// <summary>The one answer for every token that does not work, whatever the reason.</summary>
    public static ProblemResult InvalidToken() =>
        AuthErrors.EmailTokenInvalid.Problem("The link is not valid.");

    /// <summary>The <c>429</c> once an address sent too many tokens that did not work (the <c>"user_tokens"</c> limiter).</summary>
    public static ProblemResult Limited(RejectionLimiter limiter)
    {
        ArgumentNullException.ThrowIfNull(limiter);
        return CredentialErrors.TokenLookupsLimited.Problem("Too many links that do not work from this address. Wait and try again.")
            .WithHeader("Retry-After", limiter.SecondsToWindowEnd().ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Whole seconds, at least 1, for <c>Retry-After</c>.</summary>
    public static string Seconds(TimeSpan wait) =>
        Math.Max(1, (long)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
}
