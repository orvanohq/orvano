using System.Text;
using Orvano.Contracts;
using Orvano.Modules.Database.Schema;
using Orvano.Modules.Database.Types;

namespace Orvano.UnitTests.Types;

/// <summary>
/// The golden files (spec 0036, "Critical test scenarios"): the generator run on <c>fixture-schema.json</c> equals the
/// committed TypeScript, Dart and C# files in the SDK tests and the docs samples, byte for byte. Set
/// <c>ORVANO_UPDATE_GOLDEN=1</c> to rewrite them after a deliberate change.
/// </summary>
public sealed class TypesGoldenTests
{
    /// <summary>The schema version the goldens name in their first line.</summary>
    public const int FixtureVersion = 7;

    public static readonly string[] TsGoldens = ["sdks/ts/orvano/test/types/orvano-types.ts", "website/samples/typescript/orvano-types.ts"];

    public static readonly string[] DartGoldens = ["sdks/dart/orvano/test/types/orvano_types.dart", "website/samples/dart/orvano_types.dart"];

    public static readonly string[] CsGoldens = ["sdks/csharp/Orvano.Sdk.Tests/Types/OrvanoTypes.cs", "website/samples/csharp/OrvanoTypes.cs"];

    internal static SchemaDocument Fixture() =>
        SchemaDocument.FromJson(File.ReadAllText(Path.Combine(RepoRoot(), "server/tests/Orvano.UnitTests/Types/fixture-schema.json")));

    [Fact]
    public void The_typescript_goldens_equal_the_generator_output() // covers: AC-2, AC-4
    {
        Check(TypesLanguage.TypeScript, TsGoldens);
    }

    [Fact]
    public void The_dart_goldens_equal_the_generator_output() // covers: AC-2, AC-5
    {
        Check(TypesLanguage.Dart, DartGoldens);
    }

    [Fact]
    public void The_csharp_goldens_equal_the_generator_output() // covers: spec 0073 AC-11
    {
        Check(TypesLanguage.CSharp, CsGoldens);
    }

    [Fact]
    public void The_output_is_the_same_on_every_run_and_has_no_carriage_return() // covers: AC-2
    {
        foreach (var language in new[] { TypesLanguage.TypeScript, TypesLanguage.Dart, TypesLanguage.CSharp })
        {
            var first = SchemaTypes.Generate(FixtureVersion, Fixture(), language).Content;
            var second = SchemaTypes.Generate(FixtureVersion, Fixture(), language).Content;
            Assert.Equal(first, second);
            Assert.DoesNotContain('\r', first);
            Assert.EndsWith("\n", first, StringComparison.Ordinal);
            Assert.False(first.EndsWith("\n\n", StringComparison.Ordinal));
        }
    }

    private static void Check(TypesLanguage language, string[] paths)
    {
        var content = SchemaTypes.Generate(FixtureVersion, Fixture(), language).Content;
        var update = Environment.GetEnvironmentVariable("ORVANO_UPDATE_GOLDEN") == "1";
        foreach (var relative in paths)
        {
            var path = Path.Combine(RepoRoot(), relative);
            if (update)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                continue;
            }

            Assert.True(File.Exists(path), $"{relative} is missing: run the unit tests with ORVANO_UPDATE_GOLDEN=1.");
            Assert.True(content == File.ReadAllText(path), $"{relative} differs from the generator: run the unit tests with ORVANO_UPDATE_GOLDEN=1 if the change is meant.");
        }
    }

    /// <summary>The repo root: the first parent of the test's base folder that holds <c>Orvano.slnx</c>.</summary>
    internal static string RepoRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Orvano.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("No folder above the test's base folder holds Orvano.slnx.");
    }
}
