using System.Text;
using System.Text.RegularExpressions;
using Orvano.Wire.Errors;
using Orvano.Wire.Sandbox;

namespace Orvano.Infrastructure.GitHub;

/// <summary>
/// The checks on a GitHub link's fields (spec 0066, AC-8), shared by function links and site links (spec 0087, AC-1).
/// Each failure is a field error naming the field.
/// </summary>
public static partial class GitLinkRules
{
    /// <summary>The longest branch name, in UTF-8 bytes.</summary>
    public const int MaxBranchBytes = 255;

    /// <summary>The longest folder, in UTF-8 bytes.</summary>
    public const int MaxFolderBytes = 1024;

    /// <summary>Checks <c>owner/name</c>: a GitHub login, then a repository name that is not <c>.</c> or <c>..</c>.</summary>
    public static bool IsRepository(string? text)
    {
        if (text is null || text.Length > 140)
        {
            return false;
        }

        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash != text.LastIndexOf('/'))
        {
            return false;
        }

        var name = text[(slash + 1)..];
        return OwnerPattern().IsMatch(text[..slash]) && NamePattern().IsMatch(name) && name is not ("." or "..");
    }

    /// <summary>A valid git branch name of 1 to 255 UTF-8 bytes (git check-ref-format).</summary>
    public static bool IsBranch(string? branch)
    {
        if (string.IsNullOrEmpty(branch) || Encoding.UTF8.GetByteCount(branch) > MaxBranchBytes)
        {
            return false;
        }

        // @ and HEAD name the commit checked out, never a branch.
        if (branch is "@" or "HEAD" || branch.StartsWith('-') || branch.StartsWith('/') || branch.EndsWith('/') || branch.EndsWith('.')
            || branch.EndsWith(".lock", StringComparison.Ordinal) || branch.Contains("..", StringComparison.Ordinal) || branch.Contains("@{", StringComparison.Ordinal)
            || branch.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var c in branch)
        {
            if (char.IsControl(c) || c is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            {
                return false;
            }
        }

        return branch.Split('/').All(segment => !segment.StartsWith('.') && !segment.EndsWith(".lock", StringComparison.Ordinal));
    }

    /// <summary>
    /// The folder as stored: empty for the root, else a relative path that <see cref="SourcePaths.Clean"/> keeps as it is,
    /// at most 1,024 bytes, with no leading or trailing <c>/</c>. Null when it breaks a rule.
    /// </summary>
    public static string? Folder(string? folder)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return "";
        }

        if (Encoding.UTF8.GetByteCount(folder) > MaxFolderBytes || folder.StartsWith('/') || folder.EndsWith('/'))
        {
            return null;
        }

        return SourcePaths.Clean(folder) is { } clean && clean == folder ? folder : null;
    }

    /// <summary>The first field of a link that breaks a rule, named as the request names it, or null.</summary>
    public static FieldError? Check(string? repository, string? branch, string? folder, string branchField = "branch")
    {
        if (!IsRepository(repository))
        {
            return new FieldError("body", "repository", "invalid", "repository must be owner/name, such as acme/api.");
        }

        if (!IsBranch(branch))
        {
            return new FieldError("body", branchField, "invalid", $"{branchField} must be a valid git branch name of 1 to 255 bytes, such as main.");
        }

        return Folder(folder) is null
            ? new FieldError("body", "folder", "invalid", "folder must be a relative path inside the repository with no leading or trailing /, such as functions/api or apps/web, or empty for the root.")
            : null;
    }

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnerPattern();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
