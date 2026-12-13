using System.Security.Cryptography;
using Orvano.Infrastructure.Redaction;
using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Webhooks.Endpoints;

/// <summary>
/// A webhook signing secret in the Standard Webhooks form (spec 0057, AC-1): <c>whsec_</c> followed by the base64 of 32
/// random bytes. Stored only sealed (AC-16), shown once.
/// </summary>
internal static class WebhookSecret
{
    /// <summary>The text every secret starts with.</summary>
    [SecretPrefix]
    public const string Prefix = "whsec_";

    /// <summary>The <c>ISecretProtector</c> purpose; the context is the webhook's ID.</summary>
    public const string Purpose = "webhooks.signing_secret";

    /// <summary>The number of random bytes in a secret.</summary>
    public const int KeyBytes = 32;

    /// <summary>A new secret.</summary>
    public static SecretValue New() => new(Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeyBytes)));

    /// <summary>The HMAC key a secret stands for: the bytes after <c>whsec_</c>.</summary>
    public static byte[] KeyOf(SecretValue secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var text = secret.Reveal();
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new FormatException("A webhook secret starts with whsec_.");
        }

        return Convert.FromBase64String(text[Prefix.Length..]);
    }
}
