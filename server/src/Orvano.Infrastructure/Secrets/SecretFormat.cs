using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// The version 1 byte formats of spec 0009 ("Keys and formats"), the strict <c>UTF-8</c> encoding, and the purpose and
/// context grammar. Every <see cref="AesGcm"/> is made with a 16 byte tag, one per operation.
/// </summary>
internal static partial class SecretFormat
{
    public const byte Version = 0x01;
    public const int NonceLength = 12;
    public const int TagLength = 16;
    public const int DataKeyLength = 32;
    public const int KeyIdLength = 16;

    /// <summary>Version, data key ID, nonce, tag: what a protected value adds to the value's bytes.</summary>
    public const int Overhead = 1 + KeyIdLength + NonceLength + TagLength;

    /// <summary>The shortest protected value: a one byte value.</summary>
    public const int MinProtectedLength = Overhead + 1;

    /// <summary>Version, nonce, the encrypted data key, tag.</summary>
    public const int WrappedKeyLength = 1 + NonceLength + DataKeyLength + TagLength;

    public const int MaxPurposeLength = 100;
    public const int MaxContextLength = 200;

    private const int HeaderLength = 1 + KeyIdLength;

    /// <summary>Encodes and decodes with no byte order mark, and throws on text that is not valid Unicode.</summary>
    public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly byte[] WrapLabel = "orvano/secrets/wrap/v1\n"u8.ToArray();

    /// <summary>The value's <c>UTF-8</c> length. Throws <see cref="ArgumentException"/> for text that is not valid Unicode.</summary>
    public static int Utf8Length(string value, string parameter)
    {
        try
        {
            return Utf8.GetByteCount(value);
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("The text is not valid Unicode (it has a lone surrogate).", parameter);
        }
    }

    public static void RequireScope(SecretScope scope)
    {
        if (!scope.IsValid)
        {
            throw new ArgumentException("The secret scope is not set. Use SecretScope.Instance or SecretScope.ForProject.", nameof(scope));
        }
    }

    /// <summary>2 to 4 lowercase snake_case parts joined by dots, at most 100 characters, such as <c>email.smtp.password</c>.</summary>
    public static void RequirePurpose(string purpose)
    {
        if (purpose is null || purpose.Length > MaxPurposeLength || !Purpose().IsMatch(purpose))
        {
            throw new ArgumentException("A purpose is 2 to 4 lowercase snake_case parts joined by dots, at most 100 characters, such as email.smtp.password.", nameof(purpose));
        }
    }

    /// <summary>Null, or 1 to 200 characters of valid Unicode. Never logged.</summary>
    public static void RequireContext(string? context)
    {
        if (context is null)
        {
            return;
        }

        if (context.Length is < 1 or > MaxContextLength)
        {
            throw new ArgumentException("A context is null or 1 to 200 characters.", nameof(context));
        }

        Utf8Length(context, nameof(context));
    }

    /// <summary>Encrypts the value's bytes in the version 1 format under the scope's data key.</summary>
    public static byte[] Seal(Guid dataKeyId, ReadOnlySpan<byte> dataKey, SecretScope scope, string purpose, string? context, ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[Overhead + plaintext.Length];
        output[0] = Version;
        dataKeyId.TryWriteBytes(output.AsSpan(1, KeyIdLength), bigEndian: true, out _);
        var nonce = output.AsSpan(HeaderLength, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        var ciphertext = output.AsSpan(HeaderLength + NonceLength, plaintext.Length);
        var tag = output.AsSpan(output.Length - TagLength);
        var associated = ValueAssociatedData(output.AsSpan(0, HeaderLength), scope, purpose, context);

        using var aes = new AesGcm(dataKey, TagLength);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associated);
        return output;
    }

    /// <summary>The data key ID of a version 1 value, or <see langword="null"/> when the bytes are not one.</summary>
    public static Guid? DataKeyIdOf(ReadOnlySpan<byte> protectedValue) =>
        protectedValue.Length < MinProtectedLength || protectedValue[0] != Version
            ? null
            : new Guid(protectedValue.Slice(1, KeyIdLength), bigEndian: true);

    /// <summary>Decrypts a version 1 value into a new array. Returns <see langword="false"/> when the tag does not match.</summary>
    public static bool TryOpen(ReadOnlySpan<byte> dataKey, SecretScope scope, string purpose, string? context, ReadOnlySpan<byte> protectedValue, out byte[] plaintext)
    {
        var length = protectedValue.Length - Overhead;
        plaintext = new byte[length];
        var associated = ValueAssociatedData(protectedValue[..HeaderLength], scope, purpose, context);
        try
        {
            using var aes = new AesGcm(dataKey, TagLength);
            aes.Decrypt(
                protectedValue.Slice(HeaderLength, NonceLength),
                protectedValue.Slice(HeaderLength + NonceLength, length),
                protectedValue[^TagLength..],
                plaintext,
                associated);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            plaintext = [];
            return false;
        }
    }

    /// <summary>Wraps a data key in the 61 byte format, bound to its ID and scope.</summary>
    public static byte[] Wrap(ReadOnlySpan<byte> wrappingKey, Guid dataKeyId, SecretScope scope, ReadOnlySpan<byte> dataKey)
    {
        var output = new byte[WrappedKeyLength];
        output[0] = Version;
        var nonce = output.AsSpan(1, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(wrappingKey, TagLength);
        aes.Encrypt(nonce, dataKey, output.AsSpan(1 + NonceLength, DataKeyLength), output.AsSpan(1 + NonceLength + DataKeyLength), WrapAssociatedData(dataKeyId, scope));
        return output;
    }

    /// <summary>
    /// Unwraps a data key into a new pinned array. Throws <see cref="SecretProtectionException"/>: <c>UnknownFormat</c>
    /// for a wrong length or version, <c>AuthenticationFailed</c> when the tag does not match.
    /// </summary>
    public static byte[] Unwrap(ReadOnlySpan<byte> wrappingKey, Guid dataKeyId, SecretScope scope, ReadOnlySpan<byte> wrapped)
    {
        if (wrapped.Length != WrappedKeyLength || wrapped[0] != Version)
        {
            throw SecretProtectionException.For(SecretFailure.UnknownFormat, scope, null, dataKeyId);
        }

        var key = GC.AllocateArray<byte>(DataKeyLength, pinned: true);
        try
        {
            using var aes = new AesGcm(wrappingKey, TagLength);
            aes.Decrypt(wrapped.Slice(1, NonceLength), wrapped.Slice(1 + NonceLength, DataKeyLength), wrapped[(1 + NonceLength + DataKeyLength)..], key, WrapAssociatedData(dataKeyId, scope));
            return key;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(key);
            throw SecretProtectionException.For(SecretFailure.AuthenticationFailed, scope, null, dataKeyId);
        }
    }

    /// <summary>A new data key: 32 random bytes in a pinned array.</summary>
    public static byte[] NewDataKey()
    {
        var key = GC.AllocateArray<byte>(DataKeyLength, pinned: true);
        RandomNumberGenerator.Fill(key);
        return key;
    }

    // The first 17 bytes, then the scope's text form, a line feed, the purpose, a line feed and the context.
    private static byte[] ValueAssociatedData(ReadOnlySpan<byte> header, SecretScope scope, string purpose, string? context)
    {
        var text = Utf8.GetBytes($"{scope.Text}\n{purpose}\n{context}");
        var data = new byte[header.Length + text.Length];
        header.CopyTo(data);
        text.CopyTo(data.AsSpan(header.Length));
        return data;
    }

    private static byte[] WrapAssociatedData(Guid dataKeyId, SecretScope scope)
    {
        var text = Utf8.GetBytes($"{dataKeyId:D}\n{scope.Text}");
        var data = new byte[WrapLabel.Length + text.Length];
        WrapLabel.CopyTo(data, 0);
        text.CopyTo(data, WrapLabel.Length);
        return data;
    }

    // \z, not $: a purpose with a trailing line feed would break the bound data's layout.
    [GeneratedRegex("^[a-z][a-z0-9_]*(\\.[a-z][a-z0-9_]*){1,3}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Purpose();
}
