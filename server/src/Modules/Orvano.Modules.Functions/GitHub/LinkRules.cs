using Orvano.Infrastructure.GitHub;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Functions.GitHub;

/// <summary>The checks on a function link's fields (spec 0066, AC-8), through the shared <see cref="GitLinkRules"/> (spec 0087, AC-1).</summary>
internal static class LinkRules
{
    public const int MaxBranchBytes = GitLinkRules.MaxBranchBytes;

    public const int MaxFolderBytes = GitLinkRules.MaxFolderBytes;

    public static bool IsRepository(string? text) => GitLinkRules.IsRepository(text);

    public static bool IsBranch(string? branch) => GitLinkRules.IsBranch(branch);

    public static string? Folder(string? folder) => GitLinkRules.Folder(folder);

    public static FieldError? Check(string? repository, string? branch, string? folder) => GitLinkRules.Check(repository, branch, folder);
}
