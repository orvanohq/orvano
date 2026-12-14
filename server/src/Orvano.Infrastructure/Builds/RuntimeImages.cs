using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Wire.Functions;

namespace Orvano.Infrastructure.Builds;

/// <summary>
/// The <c>Functions:Runtimes</c> setting every module that builds on a runtime image reads (spec 0055, AC-1; spec 0082
/// moved it here so Sites builds on the same image). The Functions module validates it at startup.
/// </summary>
public sealed class RuntimeImageOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Functions:Runtimes";

    /// <summary>The registry and path of the runtime images (Compose <c>ORVANO_RUNTIME_REGISTRY</c>), with no port and no tag.</summary>
    public string Registry { get; set; } = FunctionRuntimes.DefaultRegistry;
}

/// <summary>
/// The exact runtime image references this <c>orvano</c> builds with (spec 0055, AC-1):
/// <c>&lt;Functions:Runtimes:Registry&gt;/orvano-runtime-&lt;id&gt;:&lt;release version&gt;</c>, never a request value.
/// </summary>
public sealed class RuntimeImages(IOptions<RuntimeImageOptions> options)
{
    /// <summary>The image reference of <paramref name="runtime"/>.</summary>
    public string Reference(FunctionRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return runtime.Reference(options.Value.Registry, FunctionRuntimes.ReleaseVersion);
    }

    /// <summary>Every runtime with its reference, as <c>function_runtime.list</c> answers.</summary>
    public FunctionRuntimeList List() =>
        new([.. FunctionRuntimes.All.Select(r => new FunctionRuntimeBody(r.Id, r.Name, r.Language, r.Version, Reference(r)))]);
}

/// <summary>Registers <see cref="RuntimeImages"/> once.</summary>
public static class RuntimeImagesRegistration
{
    /// <summary>Binds <c>Functions:Runtimes</c> and adds <see cref="RuntimeImages"/>; a second call adds nothing.</summary>
    public static IServiceCollection AddOrvanoRuntimeImages(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(RuntimeImages)))
        {
            return services;
        }

        services.AddOptions<RuntimeImageOptions>().BindConfiguration(RuntimeImageOptions.Section);
        services.TryAddSingleton<RuntimeImages>();
        return services;
    }
}
