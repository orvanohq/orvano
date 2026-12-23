using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Orvano.Wire.Sandbox;

/// <summary>
/// Names the project network a sandbox's API call came from (spec 0101, AC-1). Every sandbox reaches <c>orvano</c> through
/// the executor's one address, so the executor signs the address it holds on that project's network, and <c>orvano</c>
/// counts its per address limits on that instead. The header is <c>v1.&lt;address&gt;.&lt;unix seconds&gt;.&lt;hex HMAC-SHA256&gt;</c>,
/// read from the right, because an address holds dots of its own.
/// </summary>
public static class SandboxSource
{
    /// <summary>The header. The executor drops any copy a sandbox sends, and <c>orvano</c> never passes it on.</summary>
    public const string Header = "Orvano-Sandbox-Source";

    /// <summary>How far the header's time may be from the reader's clock.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

    private const string Version = "v1.";
    private static readonly byte[] Purpose = "orvano.sandbox_source.v1"u8.ToArray();

    /// <summary>The signing key both processes derive from the executor token (<c>Executor:Token</c>).</summary>
    /// <param name="executorToken">The shared executor token.</param>
    public static byte[] DeriveKey(string executorToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(executorToken);
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(executorToken), Purpose);
    }

    /// <summary>The header value for an address at a time.</summary>
    /// <param name="key">The key from <see cref="DeriveKey"/>.</param>
    /// <param name="address">The executor's address on the project's network.</param>
    /// <param name="now">The current time.</param>
    public static string Write(byte[] key, IPAddress address, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(address);
        var signed = Version + address + "." + now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return signed + "." + Convert.ToHexStringLower(Mac(key, signed));
    }

    /// <summary>Reads a header value; <see langword="false"/> for a wrong form, a wrong signature or a time too far away.</summary>
    /// <param name="key">The key from <see cref="DeriveKey"/>.</param>
    /// <param name="value">The header value.</param>
    /// <param name="now">The current time.</param>
    /// <param name="address">The signed address.</param>
    public static bool TryRead(byte[] key, string? value, DateTimeOffset now, [NotNullWhen(true)] out IPAddress? address)
    {
        ArgumentNullException.ThrowIfNull(key);
        address = null;
        if (value is not { Length: <= 200 } || !value.StartsWith(Version, StringComparison.Ordinal))
        {
            return false;
        }

        var macAt = value.LastIndexOf('.');
        var timeAt = macAt <= Version.Length ? -1 : value.LastIndexOf('.', macAt - 1);
        if (timeAt < Version.Length || value.Length - macAt - 1 != HMACSHA256.HashSizeInBytes * 2)
        {
            return false;
        }

        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        if (Convert.FromHexString(value.AsSpan(macAt + 1), mac, out _, out _) != System.Buffers.OperationStatus.Done
            || !CryptographicOperations.FixedTimeEquals(mac, Mac(key, value[..macAt]))
            || !long.TryParse(value.AsSpan(timeAt + 1, macAt - timeAt - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var at)
            || Math.Abs(now.ToUnixTimeSeconds() - at) > (long)MaxAge.TotalSeconds)
        {
            return false;
        }

        return IPAddress.TryParse(value.AsSpan(Version.Length, timeAt - Version.Length), out address);
    }

    private static byte[] Mac(byte[] key, string signed) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(signed));
}
