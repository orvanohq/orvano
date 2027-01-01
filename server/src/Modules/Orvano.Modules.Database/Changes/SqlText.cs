using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Orvano.Modules.Database.Changes;

/// <summary>
/// The only place migration SQL text is built from names and values (spec 0028, AC-16). A name must already match
/// <see cref="NamePattern"/> and is double quoted anyway; a literal is rendered from a value already parsed as its type.
/// </summary>
internal static partial class SqlText
{
    // The exported text ends in $, the check in \z: in .NET $ also matches before a last line feed.
    private const string NameText = "^[a-z][a-z0-9_]{0,62}";

    /// <summary>The rule for table, column and index names.</summary>
    public const string NamePattern = NameText + "$";

    private const int MaxIdentifier = 63;

    public static bool IsName(string? name) => name is not null && NameRegex().IsMatch(name);

    /// <summary>A double quoted identifier. Throws on a name that breaks the rule, so a bug cannot reach SQL.</summary>
    public static string Quote(string name)
    {
        if (!IsName(name))
        {
            throw new InvalidOperationException("A migration name reached SQL without passing the name rule.");
        }

        return "\"" + name + "\"";
    }

    /// <summary>A text literal: single quotes doubled, under <c>standard_conforming_strings = on</c>, no NUL.</summary>
    public static string TextLiteral(string value)
    {
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A NUL character reached a SQL literal.");
        }

        return "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    public static string IntegerLiteral(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string BooleanLiteral(bool value) => value ? "true" : "false";

    /// <summary>A decimal already checked against the decimal rule; quoted and cast, so no digit is lost.</summary>
    public static string DecimalLiteral(string canonical) => TextLiteral(canonical) + "::numeric";

    public static string TimeLiteral(DateTimeOffset value) =>
        TextLiteral(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)) + "::timestamptz";

    public static string JsonLiteral(string json) => TextLiteral(json) + "::jsonb";

    /// <summary>
    /// A generated name (spec 0028, "Generated names"): <c>base_suffix</c> when it fits in 63 characters, else the
    /// start of the base, the first 8 hex characters of SHA-256 of the base, and the suffix.
    /// </summary>
    public static string GeneratedName(string baseName, string suffix)
    {
        var full = baseName + "_" + suffix;
        if (full.Length <= MaxIdentifier)
        {
            return full;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(baseName)))[..8];
        var keep = MaxIdentifier - 10 - suffix.Length;
        return baseName[..keep] + "_" + hash + "_" + suffix;
    }

    public static string IndexName(string table, IReadOnlyList<string> columns, bool unique) =>
        GeneratedName(table + "_" + string.Join('_', columns), unique ? "key" : "idx");

    public static string ForeignKeyName(string table, string column) => GeneratedName(table + "_" + column, "fkey");

    public static string EnumCheckName(string table, string column) => GeneratedName(table + "_" + column, "enum");

    public static string PrimaryKeyName(string table) => GeneratedName(table, "pkey");

    [GeneratedRegex(NameText + "\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();
}
