using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Modules.Functions.Builds;

namespace Orvano.Modules.Functions.Backups;

/// <summary>The function sources folder an instance backup archives (spec 0092, AC-2): <c>Functions:SourcePath</c> without <c>tmp/</c>.</summary>
internal sealed class FunctionsBackedUpRoot(IOptions<FunctionsOptions> options) : IBackedUpRoot
{
    public string Role => "functions";

    public string Path => options.Value.SourcePath;

    public IReadOnlyList<string> Excluded { get; } = [SourceFiles.TempFolder];
}
