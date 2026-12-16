using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Orvano.Wire.Versions;

/// <summary>
/// An Orvano version (spec 0095, AC-9): SemVer 2.0, <c>major.minor.patch</c> with an optional <c>-prerelease</c> of dot
/// separated identifiers; <c>+build</c> metadata is accepted and ignored. A release tag's leading <c>v</c> is accepted,
/// and <see cref="ToString"/> never writes it, which is how <c>ORVANO_VERSION</c> and image tags spell a version.
/// Ordered by SemVer precedence: a prerelease sorts before its release, and numeric identifiers compare numerically.
/// Shared by the server and the CLI, so it stays AOT safe.
/// </summary>
public sealed class ReleaseVersion : IComparable<ReleaseVersion>, IEquatable<ReleaseVersion>
{
    private readonly string[] _prerelease;

    private ReleaseVersion(long major, long minor, long patch, string[] prerelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        _prerelease = prerelease;
    }

    /// <summary>The major number.</summary>
    public long Major { get; }

    /// <summary>The minor number.</summary>
    public long Minor { get; }

    /// <summary>The patch number.</summary>
    public long Patch { get; }

    /// <summary>The prerelease identifiers, empty for a release.</summary>
    public IReadOnlyList<string> Prerelease => _prerelease;

    /// <summary>Whether this is a prerelease (it has prerelease identifiers).</summary>
    public bool IsPrerelease => _prerelease.Length > 0;

    /// <summary>
    /// Whether this is a development build: its first prerelease identifier is exactly <c>dev</c> (lowercase), such as
    /// <c>0.3.0-dev</c> or <c>0.3.0-dev.1</c>. No images are published for one.
    /// </summary>
    public bool IsDevelopment => _prerelease.Length > 0 && string.Equals(_prerelease[0], "dev", StringComparison.Ordinal);

    /// <summary>Parses a version, or answers <see langword="null"/> when <paramref name="text"/> is not one.</summary>
    public static ReleaseVersion? TryParse(string? text) => TryParse(text, out var version) ? version : null;

    /// <summary>Parses a version; answers <see langword="false"/> when <paramref name="text"/> is not one.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out ReleaseVersion? version)
    {
        version = null;
        if (string.IsNullOrEmpty(text) || text.Length > 256)
        {
            return false;
        }

        var rest = text[0] == 'v' ? text[1..] : text;
        var plus = rest.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            if (!Identifiers(rest[(plus + 1)..], numericRule: false, out _))
            {
                return false;
            }

            rest = rest[..plus];
        }

        var prerelease = Array.Empty<string>();
        var dash = rest.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            if (!Identifiers(rest[(dash + 1)..], numericRule: true, out prerelease))
            {
                return false;
            }

            rest = rest[..dash];
        }

        var core = rest.Split('.');
        if (core.Length != 3 || !Number(core[0], out var major) || !Number(core[1], out var minor) || !Number(core[2], out var patch))
        {
            return false;
        }

        version = new ReleaseVersion(major, minor, patch, prerelease);
        return true;
    }

    /// <summary>Parses a version, or throws <see cref="FormatException"/>.</summary>
    public static ReleaseVersion Parse(string text) =>
        TryParse(text, out var version) ? version : throw new FormatException($"'{text}' is not a version such as 1.2.3 or 1.2.3-beta.1.");

    /// <summary>
    /// Compares two version strings by precedence; a string that does not parse sorts before every version, and two
    /// that do not parse are equal.
    /// </summary>
    public static int Compare(string? left, string? right) => (TryParse(left), TryParse(right)) switch
    {
        ({ } a, { } b) => a.CompareTo(b),
        (null, null) => 0,
        (null, _) => -1,
        _ => 1,
    };

    /// <inheritdoc />
    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var core = Major != other.Major ? Major.CompareTo(other.Major)
            : Minor != other.Minor ? Minor.CompareTo(other.Minor)
            : Patch.CompareTo(other.Patch);
        if (core != 0)
        {
            return core;
        }

        // A release sorts after any of its prereleases.
        if (_prerelease.Length == 0 || other._prerelease.Length == 0)
        {
            return other._prerelease.Length.CompareTo(_prerelease.Length);
        }

        for (var i = 0; i < Math.Min(_prerelease.Length, other._prerelease.Length); i++)
        {
            var compared = CompareIdentifier(_prerelease[i], other._prerelease[i]);
            if (compared != 0)
            {
                return compared;
            }
        }

        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    /// <inheritdoc />
    public bool Equals(ReleaseVersion? other) => other is not null && CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ReleaseVersion other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, string.Join('.', _prerelease));

    /// <summary>The version without a <c>v</c> and without build metadata, such as <c>0.4.0-beta.1</c>.</summary>
    public override string ToString()
    {
        var core = string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
        return _prerelease.Length == 0 ? core : $"{core}-{string.Join('.', _prerelease)}";
    }

    /// <summary>Whether <paramref name="left"/> sorts before <paramref name="right"/>.</summary>
    public static bool operator <(ReleaseVersion left, ReleaseVersion right) => left.CompareTo(right) < 0;

    /// <summary>Whether <paramref name="left"/> sorts after <paramref name="right"/>.</summary>
    public static bool operator >(ReleaseVersion left, ReleaseVersion right) => left.CompareTo(right) > 0;

    /// <summary>Whether <paramref name="left"/> sorts before or with <paramref name="right"/>.</summary>
    public static bool operator <=(ReleaseVersion left, ReleaseVersion right) => left.CompareTo(right) <= 0;

    /// <summary>Whether <paramref name="left"/> sorts after or with <paramref name="right"/>.</summary>
    public static bool operator >=(ReleaseVersion left, ReleaseVersion right) => left.CompareTo(right) >= 0;

    /// <summary>Whether two versions have the same precedence.</summary>
    public static bool operator ==(ReleaseVersion? left, ReleaseVersion? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Whether two versions differ in precedence.</summary>
    public static bool operator !=(ReleaseVersion? left, ReleaseVersion? right) => !(left == right);

    private static int CompareIdentifier(string left, string right)
    {
        var leftNumeric = IsDigits(left);
        var rightNumeric = IsDigits(right);
        if (leftNumeric && rightNumeric)
        {
            return left.Length != right.Length ? left.Length.CompareTo(right.Length) : string.CompareOrdinal(left, right);
        }

        // Numeric identifiers sort before alphanumeric ones.
        return leftNumeric ? -1 : rightNumeric ? 1 : string.CompareOrdinal(left, right);
    }

    private static bool Identifiers(string text, bool numericRule, out string[] identifiers)
    {
        identifiers = text.Split('.');
        foreach (var identifier in identifiers)
        {
            if (identifier.Length == 0 || !identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                return false;
            }

            if (numericRule && identifier.Length > 1 && identifier[0] == '0' && IsDigits(identifier))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Number(string text, out long value)
    {
        value = 0;
        return text.Length is > 0 and <= 18 && IsDigits(text) && (text.Length == 1 || text[0] != '0')
            && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsDigits(string text) => text.All(char.IsAsciiDigit);
}
