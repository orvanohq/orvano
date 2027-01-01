using System.Text.RegularExpressions;
using Orvano.Modules.Storage.Files;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Storage.Buckets;

/// <summary>The rules for a bucket's fields (spec 0041, AC-2): its name, its size limit and its allowed types.</summary>
internal static partial class BucketLimits
{
    /// <summary>The most entries <c>allowed_mime_types</c> may hold.</summary>
    public const int MaxAllowedMimeTypes = 100;

    /// <summary>The name <c>/storage/buckets/...</c> claims, so no bucket may take it.</summary>
    public const string ReservedName = "buckets";

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>Whether <paramref name="name"/> could name a bucket (the reserved name included, so a lookup simply misses).</summary>
    public static bool IsWellFormed(string? name) => name is not null && NamePattern().IsMatch(name);

    public static FieldError? CheckName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return new FieldError("body", "name", "required", "A bucket needs a name.");
        }

        if (!IsWellFormed(name))
        {
            return new FieldError("body", "name", "invalid_format",
                "A bucket name is 1 to 63 characters: lowercase letters, digits, _ and -, starting with a letter or a digit.");
        }

        return name == ReservedName
            ? new FieldError("body", "name", "reserved", "The name buckets is reserved; choose another.")
            : null;
    }

    public static FieldError? CheckMaxFileSize(long size, long maxFileSize) =>
        size < 1 || size > maxFileSize
            ? new FieldError("body", "max_file_size", "out_of_range",
                $"max_file_size is a number of bytes from 1 to {maxFileSize} (the setting Storage:MaxFileSize).")
            : null;

    /// <summary>Checks the allowed types and answers them without repeats, sorted ordinally.</summary>
    public static FieldError? CheckAllowedMimeTypes(IReadOnlyList<string?> types, out string[] normalized)
    {
        normalized = [];
        if (types.Count > MaxAllowedMimeTypes)
        {
            return new FieldError("body", "allowed_mime_types", "too_many", $"A bucket allows at most {MaxAllowedMimeTypes} types.");
        }

        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            if (type is null || !MimeTypes.IsAllowListEntry(type))
            {
                return new FieldError("body", "allowed_mime_types", "invalid_format",
                    $"Each allowed type is type/subtype or type/* in lowercase, such as image/png or image/*; '{type}' is not.");
            }

            set.Add(type);
        }

        normalized = [.. set];
        return null;
    }
}
