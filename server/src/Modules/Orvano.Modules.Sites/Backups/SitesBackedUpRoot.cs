using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Modules.Sites.Files;

namespace Orvano.Modules.Sites.Backups;

/// <summary>The site files folder an instance backup archives (spec 0092, AC-2): <c>Sites:RootPath</c> without <c>tmp/</c>.</summary>
internal sealed class SitesBackedUpRoot(IOptions<SitesOptions> options) : IBackedUpRoot
{
    public string Role => "sites";

    public string Path => options.Value.RootPath;

    public IReadOnlyList<string> Excluded { get; } = [SiteFiles.TempFolder];
}
