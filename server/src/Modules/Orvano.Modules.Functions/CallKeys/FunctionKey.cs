using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Redaction;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.CallKeys;

/// <summary>Why a function key was refused (the <c>reason</c> tag of <c>orvano.functions.call_keys.rejected</c>).</summary>
internal enum FunctionKeyRefusal
{
    Invalid,

    Expired,
}

/// <summary>
/// The function key of one call (spec 0062, AC-7): <c>orf_</c>, base64url of the payload, <c>.</c>, base64url of
/// <c>IKeyedHash.Compute("functions.call_key", text before the dot)</c>. Checked with no database read; it cannot be revoked,
/// so it lives only for its call's timeout plus <c>Functions:Calls:KeyGrace</c>.
/// </summary>
internal sealed record FunctionKey(
    OrganizationId OrganizationId,
    ProjectId ProjectId,
    FunctionId FunctionId,
    RunId RunId,
    int Depth,
    DateTimeOffset ExpiresAt,
    string FunctionName)
{
    [SecretPrefix]
    public const string Prefix = "orf_";

    public const string Purpose = "functions.call_key";

    private const byte Version = 1;

    // version, four UUIDs, depth, expiry, name length.
    private const int FixedBytes = 1 + (4 * 16) + 1 + 8 + 1;

    // The longest form: the fixed part, a 63 byte name and a 32 byte tag, encoded.
    private const int MaxLength = 4 + ((FixedBytes + 63 + 2) / 3 * 4) + 1 + 43;

    /// <summary>
    /// The scopes a function key holds: every scope of <see cref="ApiScopes.All"/> but <c>auth.forward_client_ip</c>, which a
    /// key holds alone (spec 0026).
    /// </summary>
    public static IReadOnlyList<string> Scopes { get; } = [.. ApiScopes.All.Where(s => s != ApiScopes.AuthForwardClientIp)];

    /// <summary>The key's text, signed with <paramref name="hash"/>.</summary>
    public string Issue(IKeyedHash hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        var name = Encoding.ASCII.GetBytes(FunctionName);
        var payload = new byte[FixedBytes + name.Length];
        payload[0] = Version;
        OrganizationId.Value.TryWriteBytes(payload.AsSpan(1, 16), bigEndian: true, out _);
        ProjectId.Value.TryWriteBytes(payload.AsSpan(17, 16), bigEndian: true, out _);
        FunctionId.Value.TryWriteBytes(payload.AsSpan(33, 16), bigEndian: true, out _);
        RunId.Value.TryWriteBytes(payload.AsSpan(49, 16), bigEndian: true, out _);
        payload[65] = checked((byte)Depth);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(66, 8), ExpiresAt.ToUnixTimeSeconds());
        payload[74] = (byte)name.Length;
        name.CopyTo(payload.AsSpan(FixedBytes));
        var signed = Prefix + Base64Url.EncodeToString(payload);
        return signed + "." + Base64Url.EncodeToString(hash.Compute(Purpose, Encoding.ASCII.GetBytes(signed)));
    }

    /// <summary>
    /// Reads and checks <paramref name="text"/>: its form, its tag in fixed time, then its expiry at <paramref name="now"/>.
    /// An expired key still answers its contents in <paramref name="key"/>, so the refusal can say when it expired.
    /// </summary>
    public static FunctionKeyRefusal? TryRead(string? text, IKeyedHash hash, DateTimeOffset now, out FunctionKey? key)
    {
        ArgumentNullException.ThrowIfNull(hash);
        key = null;
        if (text is null || text.Length > MaxLength || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return FunctionKeyRefusal.Invalid;
        }

        var dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0 || text.IndexOf('.', dot + 1) >= 0)
        {
            return FunctionKeyRefusal.Invalid;
        }

        var signed = text[..dot];
        var payloadText = signed[Prefix.Length..];
        var tagText = text[(dot + 1)..];
        if (!Base64Url.IsValid(payloadText) || !Base64Url.IsValid(tagText))
        {
            return FunctionKeyRefusal.Invalid;
        }

        var tag = Base64Url.DecodeFromChars(tagText);
        var expected = hash.Compute(Purpose, Encoding.ASCII.GetBytes(signed));
        if (!CryptographicOperations.FixedTimeEquals(tag, expected))
        {
            return FunctionKeyRefusal.Invalid;
        }

        // The tag matched, so the payload is ours; its shape is still checked, never trusted.
        var payload = Base64Url.DecodeFromChars(payloadText);
        if (payload.Length < FixedBytes || payload[0] != Version || payload[74] != payload.Length - FixedBytes)
        {
            return FunctionKeyRefusal.Invalid;
        }

        var name = Encoding.ASCII.GetString(payload, FixedBytes, payload.Length - FixedBytes);
        if (!Functions.FunctionName.IsValid(name))
        {
            return FunctionKeyRefusal.Invalid;
        }

        key = new FunctionKey(
            OrganizationId.From(new Guid(payload.AsSpan(1, 16), bigEndian: true)),
            ProjectId.From(new Guid(payload.AsSpan(17, 16), bigEndian: true)),
            FunctionId.From(new Guid(payload.AsSpan(33, 16), bigEndian: true)),
            RunId.From(new Guid(payload.AsSpan(49, 16), bigEndian: true)),
            payload[65],
            DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(66, 8))),
            name);
        return now >= key.ExpiresAt ? FunctionKeyRefusal.Expired : null;
    }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("ProjectId = ").Append(ProjectId).Append(", FunctionId = ").Append(FunctionId).Append(", RunId = ").Append(RunId)
            .Append(", Depth = ").Append(Depth);
        return true;
    }
}
