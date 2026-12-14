using System.Text.RegularExpressions;
using Orvano.Modules.Database.Types;

namespace Orvano.UnitTests.Types;

/// <summary>
/// Every capitalized name the SDK packages declare is reserved for generated types (spec 0036, AC-3), so a generated
/// file never shadows or clashes with an import of <c>orvano</c>, <c>orvano_flutter</c> or <c>Orvano.Sdk</c>. A new SDK type fails this
/// test until it joins <c>TypeNames.SdkNames</c>.
/// </summary>
public sealed partial class TypeNamesSdkTests
{
    [Fact]
    public void Every_sdk_type_name_is_reserved() // covers: AC-3
    {
        var root = TypesGoldenTests.RepoRoot();
        var declared = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "sdks/ts/orvano/src"), "*.ts", SearchOption.AllDirectories))
        {
            foreach (Match match in TsDeclaration().Matches(File.ReadAllText(file)))
            {
                declared.Add(match.Groups[1].Value);
            }
        }

        foreach (var package in new[] { "sdks/dart/orvano/lib", "sdks/dart/orvano_flutter/lib" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, package), "*.dart", SearchOption.AllDirectories))
            {
                foreach (Match match in DartDeclaration().Matches(File.ReadAllText(file)))
                {
                    declared.Add(match.Groups[1].Value);
                }
            }
        }

        // The C# package (spec 0073): every public type, generated or hand written.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "sdks/csharp/Orvano.Sdk"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Match match in CsDeclaration().Matches(File.ReadAllText(file)))
            {
                declared.Add(match.Groups[1].Value);
            }
        }

        Assert.NotEmpty(declared);
        Assert.Contains("OrvanoServer", declared);
        Assert.Contains("OrvanoDb", declared);
        Assert.Contains("DbQuery", declared);
        var missing = declared.Where(name => !TypeNames.ReservedTypes.Contains(name)).ToList();
        Assert.True(missing.Count == 0, $"Add to TypeNames.SdkNames: {string.Join(", ", missing)}");
    }

    [GeneratedRegex(@"^export\s+(?:declare\s+)?(?:abstract\s+)?(?:type|interface|class|function\*?|const|let|enum)\s+([A-Z][A-Za-z0-9_]*)",
        RegexOptions.Multiline)]
    private static partial Regex TsDeclaration();

    [GeneratedRegex(
        @"^(?:(?:abstract|final|sealed|base|interface|mixin)\s+)*(?:class|enum|mixin|typedef|extension\s+type(?:\s+const)?|extension)\s+([A-Z][A-Za-z0-9_]*)",
        RegexOptions.Multiline)]
    private static partial Regex DartDeclaration();

    [GeneratedRegex(
        @"^public\s+(?:(?:abstract|sealed|static|partial|readonly)\s+)*(?:class|record\s+struct|record|struct|interface|enum)\s+([A-Z][A-Za-z0-9_]*)",
        RegexOptions.Multiline)]
    private static partial Regex CsDeclaration();
}
