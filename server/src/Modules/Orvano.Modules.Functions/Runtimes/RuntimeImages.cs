using Microsoft.Extensions.Options;
using Orvano.Wire.Functions;

namespace Orvano.Modules.Functions.Runtimes;

/// <summary>
/// The exact runtime image references this <c>orvano</c> builds with (spec 0055, AC-1):
/// <c>&lt;Functions:Runtimes:Registry&gt;/orvano-runtime-&lt;id&gt;:&lt;release version&gt;</c>.
/// </summary>
internal sealed class RuntimeImages(IOptions<FunctionsOptions> options)
{
    public string Reference(FunctionRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return runtime.Reference(options.Value.Runtimes.Registry, FunctionRuntimes.ReleaseVersion);
    }

    public FunctionRuntimeList List() =>
        new([.. FunctionRuntimes.All.Select(r => new FunctionRuntimeBody(r.Id, r.Name, r.Language, r.Version, Reference(r)))]);
}
