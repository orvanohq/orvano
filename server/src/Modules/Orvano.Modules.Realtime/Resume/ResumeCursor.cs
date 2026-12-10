using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Realtime.Connections;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Resume;

/// <summary>A verified cursor: a place in the log and when the server issued it.</summary>
/// <param name="Position">The log position up to which the client had every event of its subscriptions.</param>
/// <param name="IssuedAt">When the server issued the cursor.</param>
internal readonly record struct ResumePoint(long Position, DateTimeOffset IssuedAt);

/// <summary>
/// The cursor of spec 0046 ("Cursor"): <c>rsm_</c> and the unpadded base64url of a version byte, an 8 byte random nonce,
/// the position and issue time masked with a keyed hash of the nonce, and a 16 byte tag over all of it and the
/// connection's binding (its project and credential). Another project, another credential and a forgery all fail the
/// tag alike; the text never shows the log position.
/// </summary>
internal static class ResumeCursor
{
    public const string Prefix = "rsm_";

    /// <summary>The longest text read as a cursor; anything longer is refused before decoding.</summary>
    public const int MaxLength = 128;

    public const string MaskPurpose = "realtime.resume.mask";

    public const string TagPurpose = "realtime.resume";

    private const byte Version = 1;
    private const int NonceBytes = 8;
    private const int BodyBytes = 16;
    private const int TagBytes = 16;
    private const int TotalBytes = 1 + NonceBytes + BodyBytes + TagBytes;

    /// <summary>
    /// The bytes a cursor binds: the project's ID, then the caller's credential (spec 0046, AC-6), from the same fields
    /// <see cref="ConnectionCaller.SameCallerAs"/> and the per credential cap use: <c>guest</c>, or the kind, the actor's ID
    /// and the session's ID. No list of credential kinds lives here.
    /// </summary>
    public static byte[] Binding(ProjectId project, ConnectionCaller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var credential = caller.IsGuest ? "guest" : $"{caller.ActorType}:{caller.ActorId:N}:{caller.SessionId?.Value:N}";
        var bytes = new byte[16 + Encoding.UTF8.GetByteCount(credential)];
        project.Value.TryWriteBytes(bytes.AsSpan(0, 16), bigEndian: true, out _);
        Encoding.UTF8.GetBytes(credential, bytes.AsSpan(16));
        return bytes;
    }

    /// <summary>A cursor for <paramref name="position"/>, issued at <paramref name="issuedAt"/>, for one binding.</summary>
    public static string Issue(IKeyedHash hash, ReadOnlySpan<byte> binding, long position, DateTimeOffset issuedAt)
    {
        ArgumentNullException.ThrowIfNull(hash);
        Span<byte> raw = stackalloc byte[TotalBytes];
        raw[0] = Version;
        RandomNumberGenerator.Fill(raw.Slice(1, NonceBytes));
        var body = raw.Slice(1 + NonceBytes, BodyBytes);
        BinaryPrimitives.WriteInt64BigEndian(body, position);
        BinaryPrimitives.WriteInt64BigEndian(body[8..], issuedAt.ToUnixTimeMilliseconds());
        Mask(hash, raw[..(1 + NonceBytes)], body);
        Tag(hash, raw[..(1 + NonceBytes + BodyBytes)], binding).AsSpan(0, TagBytes).CopyTo(raw[(1 + NonceBytes + BodyBytes)..]);
        return Prefix + Base64Url.EncodeToString(raw);
    }

    /// <summary>Reads a cursor issued for <paramref name="binding"/>; false for anything else, never throws.</summary>
    public static bool TryRead(IKeyedHash hash, ReadOnlySpan<byte> binding, string? text, out ResumePoint point)
    {
        ArgumentNullException.ThrowIfNull(hash);
        point = default;
        if (text is null || text.Length > MaxLength || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        // TryDecodeFromChars throws on a character outside the alphabet, so the text is checked first.
        var encoded = text.AsSpan(Prefix.Length);
        Span<byte> raw = stackalloc byte[TotalBytes + 3];
        if (!Base64Url.IsValid(encoded, out var length) || length != TotalBytes
            || !Base64Url.TryDecodeFromChars(encoded, raw, out var written) || written != TotalBytes || raw[0] != Version)
        {
            return false;
        }

        raw = raw[..TotalBytes];
        var tag = Tag(hash, raw[..(1 + NonceBytes + BodyBytes)], binding);
        if (!CryptographicOperations.FixedTimeEquals(tag.AsSpan(0, TagBytes), raw[(1 + NonceBytes + BodyBytes)..]))
        {
            return false;
        }

        Span<byte> body = stackalloc byte[BodyBytes];
        raw.Slice(1 + NonceBytes, BodyBytes).CopyTo(body);
        Mask(hash, raw[..(1 + NonceBytes)], body);
        var position = BinaryPrimitives.ReadInt64BigEndian(body);
        var milliseconds = BinaryPrimitives.ReadInt64BigEndian(body[8..]);
        if (position < 0 || milliseconds < 0 || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            return false;
        }

        point = new ResumePoint(position, DateTimeOffset.FromUnixTimeMilliseconds(milliseconds));
        return true;
    }

    // XORs the body with the first 16 bytes of the keyed hash of the version and nonce (its own purpose).
    private static void Mask(IKeyedHash hash, ReadOnlySpan<byte> header, Span<byte> body)
    {
        var pad = hash.Compute(MaskPurpose, header);
        for (var i = 0; i < BodyBytes; i++)
        {
            body[i] ^= pad[i];
        }
    }

    private static byte[] Tag(IKeyedHash hash, ReadOnlySpan<byte> signed, ReadOnlySpan<byte> binding)
    {
        var data = new byte[signed.Length + binding.Length];
        signed.CopyTo(data);
        binding.CopyTo(data.AsSpan(signed.Length));
        return hash.Compute(TagPurpose, data);
    }
}
