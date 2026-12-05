using System.Security.Cryptography;
using System.Text;

namespace Orvano.Modules.Auth.Setup;

/// <summary>
/// The setup token's format (spec 0010, "Tokens and formats"): 20 random bytes in Crockford base32, shown as eight
/// groups of four joined by <c>-</c>. Typed input and a pinned token are normalized alike: spaces and <c>-</c> removed,
/// uppercase, <c>I</c> and <c>L</c> read as <c>1</c>, <c>O</c> as <c>0</c>.
/// </summary>
internal static class SetupTokenFormat
{
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int RandomBytes = 20;
    public const int MinPinnedLength = 24;
    public const int MaxPinnedLength = 128;

    /// <summary>A new token, such as <c>7QK2-...</c>: 32 characters in eight groups of four.</summary>
    public static string Generate()
    {
        var bytes = RandomNumberGenerator.GetBytes(RandomBytes);
        var text = new StringBuilder(39);
        var buffer = 0;
        var bits = 0;
        var written = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                if (written > 0 && written % 4 == 0)
                {
                    text.Append('-');
                }

                text.Append(Alphabet[(buffer >> bits) & 31]);
                written++;
            }
        }

        CryptographicOperations.ZeroMemory(bytes);
        return text.ToString();
    }

    /// <summary>The comparable form of typed or pinned text.</summary>
    public static string Normalize(string? text)
    {
        var builder = new StringBuilder((text ?? "").Length);
        foreach (var c in text ?? "")
        {
            if (c is ' ' or '-' || char.IsWhiteSpace(c))
            {
                continue;
            }

            var upper = char.ToUpperInvariant(c);
            builder.Append(upper switch
            {
                'I' or 'L' => '1',
                'O' => '0',
                _ => upper,
            });
        }

        return builder.ToString();
    }

    /// <summary>Whether every character is in the alphabet.</summary>
    public static bool IsInAlphabet(string normalized) => normalized.Length > 0 && normalized.All(c => Alphabet.Contains(c, StringComparison.Ordinal));

    /// <summary>The rule for a pinned token: 24 to 128 characters of the alphabet after normalizing.</summary>
    public static bool IsValidPinned(string normalized) =>
        normalized.Length is >= MinPinnedLength and <= MaxPinnedLength && IsInAlphabet(normalized);
}

/// <summary>Where the claim stands at this start of <c>orvano</c>.</summary>
internal enum SetupTokenState
{
    /// <summary>The announcer has not checked the database yet: a claim answers <c>503</c>.</summary>
    Unknown,

    /// <summary>Unclaimed, with a token in memory.</summary>
    Token,

    /// <summary>The instance is claimed; no token is held.</summary>
    Claimed,
}

/// <summary>
/// The process wide holder of the setup token (spec 0010). Set by the announcer, made <see cref="SetupTokenState.Claimed"/>
/// after a real claim commit. The token lives in memory only, and is compared in fixed time on its SHA-256.
/// </summary>
internal sealed class SetupTokenHolder
{
    private readonly Lock _lock = new();
    private byte[]? _hash;

    public SetupTokenState State { get; private set; } = SetupTokenState.Unknown;

    public void SetToken(string normalized)
    {
        ArgumentException.ThrowIfNullOrEmpty(normalized);
        lock (_lock)
        {
            if (State == SetupTokenState.Claimed)
            {
                return;
            }

            _hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            State = SetupTokenState.Token;
        }
    }

    public void SetClaimed()
    {
        lock (_lock)
        {
            _hash = null;
            State = SetupTokenState.Claimed;
        }
    }

    /// <summary>
    /// Checks typed text against the held token. The state and the token are read together, so a claim that commits
    /// meanwhile makes this answer <see cref="SetupTokenCheck.Claimed"/>, never <see cref="SetupTokenCheck.Wrong"/>.
    /// A wrong character, including one outside the alphabet, never matches.
    /// </summary>
    public SetupTokenCheck Check(string? typed)
    {
        var normalized = SetupTokenFormat.Normalize(typed);
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        SetupTokenState state;
        byte[]? expected;
        lock (_lock)
        {
            state = State;
            expected = _hash;
        }

        return state switch
        {
            SetupTokenState.Unknown => SetupTokenCheck.NotReady,
            SetupTokenState.Claimed => SetupTokenCheck.Claimed,
            _ when expected is not null && CryptographicOperations.FixedTimeEquals(given, expected) && SetupTokenFormat.IsInAlphabet(normalized) => SetupTokenCheck.Right,
            _ => SetupTokenCheck.Wrong,
        };
    }
}

/// <summary>What <see cref="SetupTokenHolder.Check"/> found: one answer from one read of the holder.</summary>
internal enum SetupTokenCheck
{
    /// <summary>The announcer has not checked the database yet: a claim answers <c>503</c>.</summary>
    NotReady,

    /// <summary>The instance is claimed: a claim answers <c>409</c>, whatever token it sent.</summary>
    Claimed,

    /// <summary>A token is held and the typed text does not match it: a claim answers <c>403</c>.</summary>
    Wrong,

    /// <summary>A token is held and the typed text matches it.</summary>
    Right,
}
