using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// Standard Webhooks signatures (spec 0057, AC-10): <c>v1,</c> and the base64 HMAC SHA256 of
/// <c>{id}.{timestamp}.{body}</c> under each key, current first, separated by one space.
/// </summary>
internal static class WebhookSigner
{
    /// <summary>The <c>webhook-signature</c> header value for <paramref name="keys"/>, in order.</summary>
    public static string Sign(string messageId, long timestamp, ReadOnlySpan<byte> body, IReadOnlyList<byte[]> keys)
    {
        ArgumentNullException.ThrowIfNull(messageId);
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            throw new ArgumentException("Sign with at least one key.", nameof(keys));
        }

        var prefix = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{messageId}.{timestamp}."));
        var content = new byte[prefix.Length + body.Length];
        prefix.CopyTo(content, 0);
        body.CopyTo(content.AsSpan(prefix.Length));
        return string.Join(' ', keys.Select(key => "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, content))));
    }
}
