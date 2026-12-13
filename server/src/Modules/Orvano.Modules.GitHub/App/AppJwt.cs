using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Orvano.Modules.GitHub.App;

/// <summary>
/// The App's JWT (spec 0066, AC-11): RS256 over <c>{"alg":"RS256","typ":"JWT"}</c> and <c>iat</c> the clock less 60
/// seconds, <c>exp</c> the clock plus 8 minutes, <c>iss</c> the App's client ID. The key lives only for the signature.
/// </summary>
internal static class AppJwt
{
    /// <summary>The smallest RSA key accepted (AC-3).</summary>
    public const int MinKeyBits = 2048;

    private static readonly byte[] Header = Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}""");

    public static string Create(string pem, string clientId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(pem);
        ArgumentNullException.ThrowIfNull(clientId);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        var payload = string.Create(CultureInfo.InvariantCulture,
            $$"""{"iat":{{now.ToUnixTimeSeconds() - 60}},"exp":{{now.ToUnixTimeSeconds() + (8 * 60)}},"iss":"{{Escape(clientId)}}"}""");
        var signingInput = Base64Url.EncodeToString(Header) + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload));
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signingInput + "." + Base64Url.EncodeToString(signature);
    }

    /// <summary>Whether <paramref name="pem"/> imports as an RSA private key of at least <see cref="MinKeyBits"/> bits.</summary>
    public static bool IsUsableKey(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem) || pem.Length > 16_384)
        {
            return false;
        }

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            var parameters = rsa.ExportParameters(includePrivateParameters: true);
            return rsa.KeySize >= MinKeyBits && parameters.D is { Length: > 0 };
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    // A client ID is [A-Za-z0-9.]; anything else is escaped so the payload stays one JSON object.
    private static string Escape(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            {
                builder.Append(c);
            }
            else
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
        }

        return builder.ToString();
    }
}
