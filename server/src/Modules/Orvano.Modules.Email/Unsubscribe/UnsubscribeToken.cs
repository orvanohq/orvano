using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Unsubscribe;

/// <summary>What an unsubscribe token names: one user on one topic of one project.</summary>
internal sealed record UnsubscribeTarget(ProjectId Project, EmailTopicId Topic, UserId User);

/// <summary>
/// The unsubscribe token of spec 0054 (AC-18, "Rendering and the message"): <c>base64url(project ‖ topic ‖ user ‖ HMAC)</c>,
/// 16 bytes each for the IDs and 32 for the HMAC SHA 256 under the master key (<see cref="IKeyedHash"/>, purpose
/// <c>email.unsubscribe</c>), 107 characters with no padding. It holds no address and never expires; a master key
/// rotation voids it. Verification checks the length first and compares in constant time, before any database read.
/// </summary>
internal static class UnsubscribeToken
{
    public const string Purpose = "email.unsubscribe";

    public const int Length = 107;

    private const int IdsLength = 48;
    private const int MacLength = 32;

    public static string Create(IKeyedHash hash, UnsubscribeTarget target)
    {
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentNullException.ThrowIfNull(target);
        Span<byte> bytes = stackalloc byte[IdsLength + MacLength];
        target.Project.Value.TryWriteBytes(bytes[..16], bigEndian: true, out _);
        target.Topic.Value.TryWriteBytes(bytes[16..32], bigEndian: true, out _);
        target.User.Value.TryWriteBytes(bytes[32..48], bigEndian: true, out _);
        hash.Compute(Purpose, bytes[..IdsLength]).AsSpan().CopyTo(bytes[IdsLength..]);
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>The target of a token that verifies, else <see langword="null"/>.</summary>
    public static UnsubscribeTarget? Verify(IKeyedHash hash, string? token)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (token is null || token.Length != Length)
        {
            return null;
        }

        // The status form of the decoder never throws (TryDecodeFromChars throws on a stray character or on spare bits
        // that are not zero), and a link must answer 404, never 500. The re-encode check then allows exactly one spelling.
        Span<byte> bytes = stackalloc byte[IdsLength + MacLength];
        if (Base64Url.DecodeFromChars(token, bytes, out var consumed, out var written) != OperationStatus.Done
            || consumed != token.Length || written != bytes.Length
            || Base64Url.EncodeToString(bytes) != token)
        {
            return null;
        }

        var expected = hash.Compute(Purpose, bytes[..IdsLength]);
        if (!CryptographicOperations.FixedTimeEquals(expected, bytes[IdsLength..]))
        {
            return null;
        }

        var project = new Guid(bytes[..16], bigEndian: true);
        var topic = new Guid(bytes[16..32], bigEndian: true);
        var user = new Guid(bytes[32..48], bigEndian: true);
        return project == Guid.Empty || topic == Guid.Empty || user == Guid.Empty
            ? null
            : new UnsubscribeTarget(ProjectId.From(project), EmailTopicId.From(topic), UserId.From(user));
    }
}
