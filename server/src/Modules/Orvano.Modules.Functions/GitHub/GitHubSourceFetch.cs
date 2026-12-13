using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Modules.Functions.Builds;

namespace Orvano.Modules.Functions.GitHub;

/// <summary>
/// Downloads a commit's archive through <see cref="IGitHubSource"/> to a private temporary file (mode 600, deleted on
/// every exit) and unpacks the linked folder with <see cref="SourcePackage.PackGitHubAsync"/> into a second one, which the
/// caller owns (spec 0066, AC-9 steps 3 and 4). Throws <see cref="GitHubSourceException"/>,
/// <see cref="SourceRefusedException"/> or <see cref="SourceTooLargeException"/>.
/// </summary>
internal sealed class GitHubSourceFetch(IGitHubSource github, SourceFiles sources, IOptions<FunctionsOptions> options)
{
    public async Task<(string TempPath, PackedSource Packed)> FetchAsync(GitHubRepositoryRef repository, string commit, string folder,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var (archivePath, archive) = sources.CreateTemp();
        try
        {
            await using (archive.ConfigureAwait(false))
            {
                await github.DownloadArchiveAsync(repository, commit, archive, settings.GitHub.MaxArchiveBytes, cancellationToken).ConfigureAwait(false);
                archive.Position = 0;
                var (tarPath, tar) = sources.CreateTemp();
                var kept = false;
                try
                {
                    PackedSource packed;
                    await using (tar.ConfigureAwait(false))
                    {
                        packed = await SourcePackage.PackGitHubAsync(archive, tar, sources.Temp, folder,
                            new SourceLimits(settings.Builds.MaxUploadBytes, settings.Builds.MaxSourceBytes, settings.Builds.MaxSourceEntries),
                            new ArchiveLimits(settings.GitHub.MaxArchiveInflatedBytes, settings.GitHub.MaxArchiveEntries), cancellationToken).ConfigureAwait(false);
                    }

                    kept = true;
                    return (tarPath, packed);
                }
                finally
                {
                    if (!kept)
                    {
                        SourceFiles.TryDelete(tarPath);
                    }
                }
            }
        }
        finally
        {
            SourceFiles.TryDelete(archivePath);
        }
    }
}
