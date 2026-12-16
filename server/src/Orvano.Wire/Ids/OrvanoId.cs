using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Orvano.Wire.Ids;

/// <summary>
/// The TypeID codec for every Orvano ID: <c>&lt;prefix&gt;_&lt;26 characters&gt;</c>, where the 26 characters are the
/// lowercase Crockford base32 form of a UUIDv7 (spec 0005, "IDs"). Parsing is strict: exact length, lowercase only,
/// no trimming. The all zero value is never a valid ID.
/// </summary>
public static class OrvanoId
{
    /// <summary>The number of characters after the underscore.</summary>
    public const int SuffixLength = 26;

    /// <summary>The number of letters in every prefix.</summary>
    public const int PrefixLength = 3;

    /// <summary>The full length of an ID's text form.</summary>
    public const int Length = PrefixLength + 1 + SuffixLength;

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    private static readonly sbyte[] Decode = BuildDecodeTable();

    /// <summary>
    /// The prefix registry: the only place a prefix is decided. Exactly one entry per ID type in <c>Orvano.Wire</c>.
    /// </summary>
    public static IReadOnlyList<IdKind> Kinds { get; } =
    [
        Describe<OrganizationId>(),
        Describe<AccountId>(),
        Describe<MemberId>(),
        Describe<AccountSessionId>(),
        Describe<ProjectId>(),
        Describe<PlatformId>(),
        Describe<ApiKeyId>(),
        Describe<AgentTokenId>(),
        Describe<UserId>(),
        Describe<AuditEventId>(),
        Describe<EventId>(),
        Describe<RequestId>(),
        Describe<JobId>(),
        Describe<ScheduleId>(),
        Describe<InvitationId>(),
        Describe<SigningKeyId>(),
        Describe<UserSessionId>(),
        Describe<UserIdentityId>(),
        Describe<EmailId>(),
        Describe<MigrationId>(),
        Describe<BucketId>(),
        Describe<FileId>(),
        Describe<UploadId>(),
        Describe<EmailTopicId>(),
        Describe<EmailSendId>(),
        Describe<EmailTemplateId>(),
        Describe<WebhookId>(),
        Describe<WebhookMessageId>(),
        Describe<FunctionId>(),
        Describe<BuildId>(),
        Describe<ApprovalId>(),
        Describe<DeploymentId>(),
        Describe<OAuthClientId>(),
        Describe<RunId>(),
        Describe<TriggerId>(),
        Describe<SiteId>(),
        Describe<SiteDeploymentId>(),
        Describe<DomainId>(),
        Describe<BackupId>(),
        Describe<RestoreId>(),
        Describe<DatabaseId>(),
    ];

    /// <summary>
    /// Prefixes of secrets (<c>ork</c> for an API key secret, <c>ora</c> for an agent token secret, <c>orr</c> for a refresh
    /// token, <c>ore</c> for an email link token, <c>orc</c> for a console password reset token, <c>orl</c> for a CLI login
    /// token, <c>orf</c> for a function key). Never used for an ID, and a value that starts with one is never echoed back in an error.
    /// </summary>
    public static IReadOnlyList<string> SecretPrefixes { get; } = ["ork", "ora", "orr", "ore", "orc", "orl", "orf"];

    /// <summary>Finds the registry entry for a prefix, or <see langword="null"/> when no ID type uses it.</summary>
    public static IdKind? FindByPrefix(ReadOnlySpan<char> prefix)
    {
        foreach (var kind in Kinds)
        {
            if (prefix.SequenceEqual(kind.Prefix))
            {
                return kind;
            }
        }

        return null;
    }

    /// <summary>Finds the registry entry for an ID type, or <see langword="null"/> when the type is not an ID.</summary>
    public static IdKind? FindByType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var plain = Nullable.GetUnderlyingType(type) ?? type;

        foreach (var kind in Kinds)
        {
            if (kind.ClrType == plain)
            {
                return kind;
            }
        }

        return null;
    }

    /// <summary>Whether the text starts with a secret prefix and its underscore, such as <c>ork_</c>.</summary>
    public static bool LooksLikeSecret(ReadOnlySpan<char> text)
    {
        foreach (var prefix in SecretPrefixes)
        {
            if (text.Length > prefix.Length && text.StartsWith(prefix, StringComparison.Ordinal) && text[prefix.Length] == '_')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Renders a prefix and a UUID as <c>&lt;prefix&gt;_&lt;suffix&gt;</c>.</summary>
    public static string Format(string prefix, Guid value)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        return string.Create(prefix.Length + 1 + SuffixLength, (prefix, value), static (span, state) =>
        {
            state.prefix.AsSpan().CopyTo(span);
            span[state.prefix.Length] = '_';
            WriteSuffix(state.value, span[(state.prefix.Length + 1)..]);
        });
    }

    /// <summary>Renders only the 26 character suffix of a UUID.</summary>
    public static string FormatSuffix(Guid value) =>
        string.Create(SuffixLength, value, static (span, guid) => WriteSuffix(guid, span));

    /// <summary>
    /// Parses text as an ID of type <typeparamref name="T"/>. On failure, <paramref name="error"/> says whether the
    /// text is a well formed ID of another registered kind (<see cref="IdParseFailure.WrongType"/>) or anything else
    /// (<see cref="IdParseFailure.Invalid"/>).
    /// </summary>
    public static bool TryParse<T>(string? text, out T id, [NotNullWhen(false)] out IdParseError? error)
        where T : struct, IOrvanoId<T>
    {
        if (TryParse(text, FindByType(typeof(T))!, out var value, out error))
        {
            id = T.From(value);
            return true;
        }

        id = default;
        return false;
    }

    /// <summary>
    /// Parses text as an ID of the given kind and returns its UUID. Used where the ID type is only known at run
    /// time, such as the error handler that reports a failed route parameter.
    /// </summary>
    public static bool TryParse(string? text, IdKind expected, out Guid value, [NotNullWhen(false)] out IdParseError? error)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var span = text.AsSpan();

        if (span.Length == Length && span[PrefixLength] == '_' && TryReadSuffix(span[(PrefixLength + 1)..], out var parsed) && parsed != Guid.Empty)
        {
            var prefix = span[..PrefixLength];
            if (prefix.SequenceEqual(expected.Prefix))
            {
                value = parsed;
                error = null;
                return true;
            }

            if (FindByPrefix(prefix) is { } found)
            {
                value = Guid.Empty;
                error = new IdParseError(IdParseFailure.WrongType, expected, found, LooksLikeSecret: false);
                return false;
            }
        }

        value = Guid.Empty;
        error = new IdParseError(IdParseFailure.Invalid, expected, Found: null, LooksLikeSecret(span));
        return false;
    }

    /// <summary>Parses text that must be an ID of type <typeparamref name="T"/>, or throws <see cref="FormatException"/>.</summary>
    public static T Parse<T>(string text)
        where T : struct, IOrvanoId<T> =>
        TryParse<T>(text, out var id, out var error) ? id : throw new FormatException(error.Describe());

    /// <summary>Rejects the all zero UUID, which is never a valid ID.</summary>
    public static Guid RequireNonEmpty(Guid value, string prefix) =>
        value == Guid.Empty
            ? throw new ArgumentException($"The all zero UUID is not a valid {prefix}_ ID.", nameof(value))
            : value;

    private static void WriteSuffix(Guid value, Span<char> destination)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes, bigEndian: true, out _);
        var number = BinaryPrimitives.ReadUInt128BigEndian(bytes);

        // 26 characters of 5 bits hold 130 bits: the 128 bits of the UUID with two zero bits in front.
        for (var i = SuffixLength - 1; i >= 0; i--)
        {
            destination[i] = Alphabet[(int)(number & 31)];
            number >>= 5;
        }
    }

    private static bool TryReadSuffix(ReadOnlySpan<char> suffix, out Guid value)
    {
        value = Guid.Empty;

        // The first character carries the two zero bits, so it is 0 to 7.
        if (suffix.Length != SuffixLength || suffix[0] > '7')
        {
            return false;
        }

        UInt128 number = 0;
        foreach (var character in suffix)
        {
            var digit = character < 128 ? Decode[character] : (sbyte)-1;
            if (digit < 0)
            {
                return false;
            }

            number = (number << 5) | (uint)digit;
        }

        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, number);
        value = new Guid(bytes, bigEndian: true);
        return true;
    }

    private static sbyte[] BuildDecodeTable()
    {
        var table = new sbyte[128];
        Array.Fill(table, (sbyte)-1);
        for (var i = 0; i < Alphabet.Length; i++)
        {
            table[Alphabet[i]] = (sbyte)i;
        }

        return table;
    }

    private static IdKind Describe<T>()
        where T : struct, IOrvanoId<T> =>
        new(T.Prefix, T.Kind, T.KindWithArticle, typeof(T));
}

/// <summary>One entry of the prefix registry.</summary>
/// <param name="Prefix">Three lowercase letters, such as <c>prj</c>.</param>
/// <param name="Kind">What the ID names, such as <c>project</c>.</param>
/// <param name="KindWithArticle">The kind with its article, such as <c>a project</c>.</param>
/// <param name="ClrType">The ID type in <c>Orvano.Wire</c>.</param>
public sealed record IdKind(string Prefix, string Kind, string KindWithArticle, Type ClrType);

/// <summary>Why a text is not the ID that was expected.</summary>
public enum IdParseFailure
{
    /// <summary>Not a valid ID of any kind (wrong length, bad characters, unknown prefix, zero value).</summary>
    Invalid,

    /// <summary>A well formed ID, but of another registered kind.</summary>
    WrongType,
}

/// <summary>The result of a failed parse.</summary>
/// <param name="Failure">Whether the text is invalid or a well formed ID of another kind.</param>
/// <param name="Expected">The kind that was expected.</param>
/// <param name="Found">The kind that was received, known only for <see cref="IdParseFailure.WrongType"/>.</param>
/// <param name="LooksLikeSecret">The text starts with a secret prefix, so it must never be echoed back.</param>
public sealed record IdParseError(IdParseFailure Failure, IdKind Expected, IdKind? Found, bool LooksLikeSecret)
{
    /// <summary>A sentence for logs and exceptions. It never repeats the text that failed.</summary>
    public string Describe() => Failure == IdParseFailure.WrongType && Found is not null
        ? $"Expected {Expected.KindWithArticle} ID ({Expected.Prefix}_...), got {Found.KindWithArticle} ID ({Found.Prefix}_...)."
        : $"The value is not a valid {Expected.Kind} ID.";
}
