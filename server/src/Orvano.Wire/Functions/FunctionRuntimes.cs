using System.Reflection;
using System.Text.RegularExpressions;

namespace Orvano.Wire.Functions;

/// <summary>
/// One function runtime (spec 0055, AC-1): an Orvano runtime image on a pinned upstream base, with its build script
/// and HTTP shim inside.
/// </summary>
/// <param name="Id">The runtime ID a function names, such as <c>node22</c>.</param>
/// <param name="Name">The display name, such as <c>Node.js 22</c>.</param>
/// <param name="Language">The handler's language: <c>javascript</c>, <c>dart</c> or <c>csharp</c>.</param>
/// <param name="Version">The upstream major the image is pinned to, such as <c>22</c>.</param>
/// <param name="ExcludedFolders">Folders the CLI leaves out of an upload: the runtime's own outputs.</param>
public sealed record FunctionRuntime(string Id, string Name, string Language, string Version, IReadOnlyList<string> ExcludedFolders)
{
    /// <summary>The image name without registry or tag: <c>orvano-runtime-</c> and the ID.</summary>
    public string ImageName => $"orvano-runtime-{Id}";

    /// <summary>The build command, run in <c>/workspace</c>.</summary>
    public IReadOnlyList<string> BuildCommand { get; } = ["/opt/orvano/bin/build"];

    /// <summary>The command a built image starts with.</summary>
    public IReadOnlyList<string> StartCommand { get; } = ["/opt/orvano/bin/start"];

    /// <summary>The exact image reference: <c>&lt;registry&gt;/orvano-runtime-&lt;id&gt;:&lt;version&gt;</c>.</summary>
    public string Reference(string registry, string version) => $"{registry}/{ImageName}:{version}";
}

/// <summary>
/// The one list of function runtimes (spec 0055, AC-1), shared by <c>orvano</c>, the executor and the CLI.
/// </summary>
public static partial class FunctionRuntimes
{
    /// <summary>The default registry of the runtime images.</summary>
    public const string DefaultRegistry = "ghcr.io/orvanohq";

    /// <summary>Node.js 22: a default exported <c>(Request) =&gt; Response</c> handler.</summary>
    public static FunctionRuntime Node22 { get; } = new("node22", "Node.js 22", "javascript", "22", [".git", ".orvano", "node_modules"]);

    /// <summary>Dart 3: a top level <c>handle(HttpRequest)</c> in <c>lib/main.dart</c>.</summary>
    public static FunctionRuntime Dart3 { get; } = new("dart3", "Dart 3", "dart", "3", [".git", ".orvano", ".dart_tool", "build"]);

    /// <summary>.NET 10: a static <c>Function.HandleAsync(HttpContext)</c> in a class library.</summary>
    public static FunctionRuntime Dotnet10 { get; } = new("dotnet10", ".NET 10", "csharp", "10", [".git", ".orvano", "bin", "obj"]);

    /// <summary>Every runtime, in the order lists show them.</summary>
    public static IReadOnlyList<FunctionRuntime> All { get; } = [Node22, Dart3, Dotnet10];

    /// <summary>The runtime with this ID, or null.</summary>
    public static FunctionRuntime? Find(string? id) => All.FirstOrDefault(r => r.Id == id);

    /// <summary>
    /// The release version every runtime image of this build carries: the assembly's informational version up to any
    /// <c>+</c>, such as <c>0.3.0-dev</c> in a contributor checkout or <c>1.2.0</c> in a release.
    /// </summary>
    public static string ReleaseVersion { get; } = ReadVersion();

    /// <summary>
    /// Whether <paramref name="registry"/> can prefix a runtime image: one or more lowercase path components the socket
    /// proxy's reference pattern takes, with no port and no tag.
    /// </summary>
    public static bool IsValidRegistry(string? registry) => registry is { Length: > 0 and <= 255 } && RegistryText().IsMatch(registry);

    /// <summary>The exact reference of every runtime image in <paramref name="registry"/> at <see cref="ReleaseVersion"/>.</summary>
    public static IReadOnlyList<string> References(string registry) => [.. All.Select(r => r.Reference(registry, ReleaseVersion))];

    private static string ReadVersion()
    {
        var version = typeof(FunctionRuntimes).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(FunctionRuntimes).Assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }

    [GeneratedRegex("^[a-z0-9]+([._-][a-z0-9]+)*(/[a-z0-9]+([._-][a-z0-9]+)*)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegistryText();
}
