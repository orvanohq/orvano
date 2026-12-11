using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Inspector;

/// <summary>A verified inspector cursor: a place in the log, when it was issued, and when its session started.</summary>
/// <param name="Position">The log position every event up to which the inspector has already read.</param>
/// <param name="IssuedAt">When the server issued this cursor.</param>
/// <param name="OpenedAt">When the audited open that started the session ran; kept by every later cursor.</param>
internal readonly record struct InspectorPoint(long Position, DateTimeOffset IssuedAt, DateTimeOffset OpenedAt);

/// <summary>
/// The inspector cursor of spec 0050 ("Cursor"): <c>ins_</c> and the unpadded base64url of a version byte, an 8 byte
/// random nonce, a 24 byte body (position, issue time, open time) masked with a keyed hash of the nonce, and a 16 byte
/// tag over all of it and the binding (the project and the caller). Built like the resume cursor (spec 0046) with its
/// own purposes, so neither kind passes as the other. Another project, another caller and a forgery fail alike, and the
/// text never shows the log position.
/// </summary>
internal static class InspectorCursor
{
    public const string Prefix = "ins_";

    /// <summary>The longest text read as a cursor; anything longer is refused before decoding.</summary>
    public const int MaxLength = 128;

    public const string MaskPurpose = "realtime.inspector.mask";

    public const string TagPurpose = "realtime.inspector";

    private const byte Version = 1;
    private const int NonceBytes = 8;
    private const int BodyBytes = 24;
    private const int TagBytes = 16;
    private const int HeaderBytes = 1 + NonceBytes;
    private const int TotalBytes = HeaderBytes + BodyBytes + TagBytes;

    /// <summary>The bytes a cursor binds: the project's ID, then <c>&lt;actor type&gt;:&lt;actor id&gt;</c> of the caller.</summary>
    public static byte[] Binding(ProjectId project, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var caller = $"{actor.Type.ToName()}:{actor.Id:N}";
        var bytes = new byte[16 + Encoding.UTF8.GetByteCount(caller)];
        project.Value.TryWriteBytes(bytes.AsSpan(0, 16), bigEndian: true, out _);
        Encoding.UTF8.GetBytes(caller, bytes.AsSpan(16));
        return bytes;
    }

    /// <summary>A cursor for one binding.</summary>
    public static string Issue(IKeyedHash hash, ReadOnlySpan<byte> binding, InspectorPoint point)
    {
        ArgumentNullException.ThrowIfNull(hash);
        Span<byte> raw = stackalloc byte[TotalBytes];
        raw[0] = Version;
        RandomNumberGenerator.Fill(raw.Slice(1, NonceBytes));
        var body = raw.Slice(HeaderBytes, BodyBytes);
        BinaryPrimitives.WriteInt64BigEndian(body, point.Position);
        BinaryPrimitives.WriteInt64BigEndian(body[8..], point.IssuedAt.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt64BigEndian(body[16..], point.OpenedAt.ToUnixTimeMilliseconds());
        Mask(hash, raw[..HeaderBytes], body);
        Tag(hash, raw[..(HeaderBytes + BodyBytes)], binding).AsSpan(0, TagBytes).CopyTo(raw[(HeaderBytes + BodyBytes)..]);
        return Prefix + Base64Url.EncodeToString(raw);
    }

    /// <summary>Reads a cursor issued for <paramref name="binding"/>; false for anything else, never throws.</summary>
    public static bool TryRead(IKeyedHash hash, ReadOnlySpan<byte> binding, string? text, out InspectorPoint point)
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
        var tag = Tag(hash, raw[..(HeaderBytes + BodyBytes)], binding);
        if (!CryptographicOperations.FixedTimeEquals(tag.AsSpan(0, TagBytes), raw[(HeaderBytes + BodyBytes)..]))
        {
            return false;
        }

        Span<byte> body = stackalloc byte[BodyBytes];
        raw.Slice(HeaderBytes, BodyBytes).CopyTo(body);
        Mask(hash, raw[..HeaderBytes], body);
        var position = BinaryPrimitives.ReadInt64BigEndian(body);
        var issued = BinaryPrimitives.ReadInt64BigEndian(body[8..]);
        var opened = BinaryPrimitives.ReadInt64BigEndian(body[16..]);
        var max = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
        if (position < 0 || issued < 0 || opened < 0 || issued > max || opened > max)
        {
            return false;
        }

        point = new InspectorPoint(position, DateTimeOffset.FromUnixTimeMilliseconds(issued), DateTimeOffset.FromUnixTimeMilliseconds(opened));
        return true;
    }

    // XORs the body with the first 24 bytes of the keyed hash (an HMAC-SHA256, 32 bytes) of the version and nonce.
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
