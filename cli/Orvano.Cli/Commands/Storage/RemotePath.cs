using System.Text;
using System.Text.RegularExpressions;

namespace Orvano.Cli.Commands.Storage;

/// <summary>A file in a bucket, as <c>&lt;bucket&gt;:&lt;path&gt;</c> names it (spec 0070, AC-15).</summary>
/// <param name="Bucket">The bucket's name.</param>
/// <param name="Path">What follows the colon: a file ID, a file name, a prefix, or empty.</param>
internal sealed partial record RemotePath(string Bucket, string Path)
{
    /// <summary>Whether <see cref="Path"/> is a file ID (<c>fil_</c> and 26 characters of Crockford's base 32).</summary>
    public bool IsFileId => FileIdPattern().IsMatch(Path);

    public override string ToString() => $"{Bucket}:{Path}";

    /// <summary>
    /// The remote path an argument names, or null for a local one: local when it starts with <c>./</c>, <c>../</c>,
    /// <c>/</c>, <c>~</c> or a Windows drive, or is <c>-</c>; else remote when the text before the first <c>:</c> is a
    /// bucket name (spec 0041's rule, which the contract does not carry).
    /// </summary>
    public static RemotePath? Parse(string argument)
    {
        if (argument == "-" || argument.StartsWith("./", StringComparison.Ordinal) || argument.StartsWith("../", StringComparison.Ordinal)
            || argument.StartsWith('/') || argument.StartsWith('~') || argument.StartsWith(".\\", StringComparison.Ordinal)
            || argument.StartsWith("..\\", StringComparison.Ordinal) || DrivePattern().IsMatch(argument))
        {
            return null;
        }

        var colon = argument.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return null;
        }

        var bucket = argument[..colon];
        return BucketPattern().IsMatch(bucket) && bucket != "buckets"
            ? new RemotePath(bucket, argument[(colon + 1)..].Normalize(NormalizationForm.FormC))
            : null;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex BucketPattern();

    [GeneratedRegex("^fil_[0-9a-hjkmnp-tv-z]{26}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex FileIdPattern();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]", RegexOptions.CultureInvariant)]
    private static partial Regex DrivePattern();
}
