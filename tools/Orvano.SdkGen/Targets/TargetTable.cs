using Orvano.SdkGen.Contract;

namespace Orvano.SdkGen.Targets;

/// <summary>The language a target writes.</summary>
internal enum Language
{
    TypeScript,
    Dart,

    /// <summary>The CLI's operation table (spec 0070).</summary>
    CSharp,

    /// <summary>The CLI's command list page on the docs site (spec 0070).</summary>
    Markdown,

    /// <summary>The C# SDK package (spec 0073); kept apart from the CLI's <see cref="CSharp"/>.</summary>
    CSharpSdk,

    /// <summary>The API reference pages on the docs site (spec 0099), for every surface.</summary>
    Reference,
}

/// <summary>
/// One target of spec 0015 ("Targets"): the operations it holds, the folder it owns and how it reaches the seam.
/// </summary>
/// <param name="Id">The name <c>--target</c> takes.</param>
/// <param name="Language">The language it writes.</param>
/// <param name="Surface">The surface of its own operations.</param>
/// <param name="BaseId">The target it builds on (a server target on its client target), or null.</param>
/// <param name="Folder">The owned folder for the real contract, relative to the root, ending in <c>/</c>.</param>
/// <param name="FixtureFolder">The owned folder for the fixture contract.</param>
/// <param name="SeamPath">The seam: a package import, or a path relative to the root that each file imports relatively.</param>
/// <param name="SeamIsRelative">Whether <paramref name="SeamPath"/> is a repo path to import relatively.</param>
internal sealed record TargetSpec(
    string Id,
    Language Language,
    Surface Surface,
    string? BaseId,
    string Folder,
    string FixtureFolder,
    string SeamPath,
    bool SeamIsRelative)
{
    /// <summary>The owned folder of the chosen layout.</summary>
    public string OwnedFolder(bool fixture) => fixture ? FixtureFolder : Folder;

    public override string ToString() => Id;
}

/// <summary>The nine targets. The table lives in code; there is no config file.</summary>
internal static class TargetTable
{
    private const string TsSeam = "sdks/ts/orvano/src/core/index.ts";
    private const string DartSeam = "package:orvano/src/core/core.dart";

    public static readonly IReadOnlyList<TargetSpec> All =
    [
        new("ts-client", Language.TypeScript, Surface.Client, null,
            "sdks/ts/orvano/src/generated/client/", "sdks/ts/orvano/test/fixture/generated/client/", TsSeam, true),
        new("ts-server", Language.TypeScript, Surface.Server, "ts-client",
            "sdks/ts/orvano/src/generated/server/", "sdks/ts/orvano/test/fixture/generated/server/", TsSeam, true),
        new("ts-management", Language.TypeScript, Surface.Management, null,
            "sdks/ts/management/src/generated/", "sdks/ts/management/test/fixture/generated/", "orvano", false),
        new("dart-client", Language.Dart, Surface.Client, null,
            "sdks/dart/orvano/lib/src/generated/client/", "sdks/dart/orvano/test/fixture/generated/client/", DartSeam, false),
        new("dart-server", Language.Dart, Surface.Server, "dart-client",
            "sdks/dart/orvano/lib/src/generated/server/", "sdks/dart/orvano/test/fixture/generated/server/", DartSeam, false),
        new("cli", Language.CSharp, Surface.Management, null,
            "cli/Orvano.Cli/Generated/", "tools/fixtures/sdk-output/cli/", "", false),
        new("cs-server", Language.CSharpSdk, Surface.Server, null,
            "sdks/csharp/Orvano.Sdk/Generated/", "sdks/csharp/Orvano.Sdk.Tests/Fixture/Generated/", "", false),
        new("cli-docs", Language.Markdown, Surface.Management, null,
            "website/src/content/docs/docs/cli/commands/", "tools/fixtures/sdk-output/cli-docs/", "", false),
        new("api-docs", Language.Reference, Surface.Management, null,
            "website/src/content/docs/docs/api/reference/", "tools/fixtures/sdk-output/api-docs/", "", false),
    ];

    /// <summary>Whether a target reads the command map (spec 0070).</summary>
    public static bool UsesCommandMap(TargetSpec spec) => spec.Language is Language.CSharp or Language.Markdown;

    public static TargetSpec? Find(string id) => All.FirstOrDefault(t => t.Id == id);
}
