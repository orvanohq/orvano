using System.Text;
using System.Text.RegularExpressions;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Model;
using static Orvano.SdkGen.Tests.TestContract;

namespace Orvano.SdkGen.Tests;

/// <summary>
/// The surface wall, the security property of spec 0015 (AC-4): proven on the model and on the committed files, for the
/// real contract and the fixture. The reach here is worked out again on its own, so a bug in the builder cannot hide.
/// </summary>
public sealed partial class SurfaceWallTests
{
    public static TheoryData<bool> Layouts => [false, true];

    private static ContractSet Read(bool fixture) => fixture ? ReadFixture() : ReadReal();

    private static IReadOnlyDictionary<string, TargetModel> Models(ContractSet contract)
    {
        var (targets, problems) = SdkModelBuilder.Build(contract, "openapi.json");
        Assert.Empty(problems);
        return targets;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Each_target_holds_only_its_surface(bool fixture)
    {
        var models = Models(Read(fixture));

        foreach (var id in new[] { "ts-client", "dart-client" })
        {
            Assert.All(models[id].Operations, o => Assert.Equal(Surface.Client, o.Surface));
        }

        foreach (var id in new[] { "ts-server", "dart-server" })
        {
            Assert.All(models[id].Operations, o => Assert.Equal(Surface.Server, o.Surface));
            Assert.All(models[id].BaseServices.SelectMany(s => s.Operations), o => Assert.Equal(Surface.Client, o.Surface));
        }

        Assert.All(models["ts-management"].Operations, o => Assert.Equal(Surface.Management, o.Surface));

        // The C# package holds both groups in one (spec 0073): server operations on client ones, nothing imported.
        Assert.All(models["cs-server"].Operations, o => Assert.Equal(Surface.Server, o.Surface));
        Assert.All(models["cs-server"].BaseServices.SelectMany(s => s.Operations), o => Assert.Equal(Surface.Client, o.Surface));
        Assert.Empty(models["cs-server"].ImportedModels);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void No_published_target_emits_a_management_only_model(bool fixture)
    {
        var contract = Read(fixture);
        var models = Models(contract);
        var managementOnly = ManagementOnly(contract);
        var serverOnly = ServerOnly(contract);

        Assert.NotEmpty(managementOnly);
        foreach (var id in new[] { "ts-client", "ts-server", "dart-client", "dart-server", "cs-server" })
        {
            Assert.Empty(models[id].Models.Intersect(managementOnly));
        }

        Assert.Empty(models["ts-client"].Models.Intersect(serverOnly));
        Assert.Empty(models["dart-client"].Models.Intersect(serverOnly));
    }

    [Fact]
    public void A_model_reached_by_server_and_management_is_in_both()
    {
        var models = FixtureModels();

        Assert.Contains("SprocketBody", models["ts-server"].Models);
        Assert.Contains("SprocketBody", models["ts-management"].Models);
        Assert.DoesNotContain("SprocketBody", models["ts-client"].Models);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void No_management_ID_path_or_type_is_in_a_published_package(bool fixture)
    {
        var contract = Read(fixture);
        var management = contract.Operations.Where(o => o.Surface == Surface.Management).ToList();
        var published = contract.Operations.Where(o => o.Surface != Surface.Management).ToList();
        var files = PackageFiles(fixture, "sdks/ts/orvano", "sdks/dart/orvano").Concat(CSharpFiles(fixture)).ToList();

        Assert.NotEmpty(files);
        Assert.Contains(files, f => f.Path.EndsWith(".cs", StringComparison.Ordinal));
        AssertWall(files, management, published, ManagementOnly(contract));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void No_server_only_ID_path_or_type_is_in_a_client_folder(bool fixture)
    {
        var contract = Read(fixture);
        var server = contract.Operations.Where(o => o.Surface == Surface.Server).ToList();
        var client = contract.Operations.Where(o => o.Surface == Surface.Client).ToList();
        var files = PackageFiles(fixture, "sdks/ts/orvano", "sdks/dart/orvano")
            .Where(f => f.Path.Contains("/generated/client/", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(files);
        AssertWall(files, server, client, ServerOnly(contract));
    }

    [Fact]
    public void The_scan_finds_a_planted_management_call()
    {
        var contract = ReadFixture();
        var management = contract.Operations.Where(o => o.Surface == Surface.Management).ToList();
        var planted = new List<(string Path, string Text)>
        {
            ("planted.ts", "const x: Gizmo = await t.request({ operation: \"gizmo.list\", path: \"/v1/gizmos\" });"),
        };

        Assert.ThrowsAny<Exception>(() => AssertWall(planted, management, [], ManagementOnly(contract)));
    }

    private static void AssertWall(
        List<(string Path, string Text)> files,
        List<OperationRecord> walledOff,
        List<OperationRecord> allowed,
        HashSet<string> walledOffSchemas)
    {
        var ids = walledOff.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        var allowedPaths = allowed.Select(o => NormalPath(o.Path)).ToHashSet(StringComparer.Ordinal);
        var paths = walledOff.Select(o => NormalPath(o.Path)).Where(p => !allowedPaths.Contains(p)).ToHashSet(StringComparer.Ordinal);
        var types = walledOffSchemas.Select(Naming.ModelName).ToHashSet(StringComparer.Ordinal);

        foreach (var (path, text) in files)
        {
            foreach (var literal in StringLiterals(text))
            {
                Assert.False(ids.Contains(literal), $"{path} holds the operation ID {literal}.");
                Assert.False(paths.Contains(NormalPath(literal)), $"{path} holds the path {literal}.");
            }

            // C# can name a type only when the package declares it, and only the generated files declare models, so the
            // hand written C# files are checked for IDs and paths only. In the generated ones a property may share a
            // model's name (Bucket on an upload): member declarations, accesses and assignments are blanked first.
            if (path.EndsWith(".cs", StringComparison.Ordinal) && !path.Contains("/Generated/", StringComparison.Ordinal))
            {
                continue;
            }

            var code = Identifiers(path.EndsWith(".cs", StringComparison.Ordinal)
                ? MemberNames().Replace(MemberAccess().Replace(text, "._"), "$1_$2")
                : text);
            foreach (var type in types)
            {
                Assert.False(code.Contains(type), $"{path} names the type {type}.");
            }
        }
    }

    // ---- reach, worked out again from the records ----

    private static HashSet<string> ManagementOnly(ContractSet contract)
    {
        var management = Reach(contract, contract.Operations.Where(o => o.Surface == Surface.Management));
        if (contract.Operations.Any(o => o.Surface == Surface.Management && o.ProjectScope != ProjectScope.None))
        {
            management.Add(ContractReader.ProjectIdSchema);
        }

        management.ExceptWith(Reach(contract, contract.Operations.Where(o => o.Surface != Surface.Management)));
        return management;
    }

    private static HashSet<string> ServerOnly(ContractSet contract)
    {
        var server = Reach(contract, contract.Operations.Where(o => o.Surface == Surface.Server));
        server.ExceptWith(Reach(contract, contract.Operations.Where(o => o.Surface == Surface.Client)));
        return server;
    }

    private static HashSet<string> Reach(ContractSet contract, IEnumerable<OperationRecord> operations)
    {
        var pending = new Stack<TypeRef>();
        foreach (var operation in operations)
        {
            operation.Parameters.ToList().ForEach(p => pending.Push(p.Type));
            if (operation.BodySchema is { } body)
            {
                pending.Push(new NamedType(body));
            }

            if (operation.Response.SchemaName is { } answer)
            {
                pending.Push(new NamedType(answer));
            }

            if (operation.DryRun)
            {
                pending.Push(new NamedType(ContractReader.DryRunResultSchema));
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var type))
        {
            switch (type)
            {
                case NamedType named when seen.Add(named.SchemaName):
                    if (contract.Schemas[named.SchemaName] is ObjectSchema obj)
                    {
                        obj.Properties.ToList().ForEach(p => pending.Push(p.Type));
                    }

                    break;
                case ArrayType array:
                    pending.Push(array.Item);
                    break;
                case NullableType nullable:
                    pending.Push(nullable.Inner);
                    break;
            }
        }

        return seen;
    }

    // ---- reading the files ----

    /// <summary>
    /// The TypeScript and Dart files of the packages: for the fixture the files under <c>test/</c> (its output and the
    /// tests on it), for the real contract every other file (generated and hand written).
    /// </summary>
    private static IEnumerable<(string Path, string Text)> PackageFiles(bool fixture, params string[] packages)
    {
        foreach (var package in packages)
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, package), "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(Root, file).Replace('\\', '/');
                if ((relative.EndsWith(".ts", StringComparison.Ordinal) || relative.EndsWith(".dart", StringComparison.Ordinal))
                    && !relative.Contains("/node_modules/", StringComparison.Ordinal)
                    && !relative.Contains("/.dart_tool/", StringComparison.Ordinal)
                    && relative[package.Length..].StartsWith("/test/", StringComparison.Ordinal) == fixture)
                {
                    yield return (relative, File.ReadAllText(file));
                }
            }
        }
    }

    /// <summary>
    /// The C# package's files (spec 0073): for the fixture the test project (its output and the tests on it), for the
    /// real contract the package itself, generated and hand written.
    /// </summary>
    private static IEnumerable<(string Path, string Text)> CSharpFiles(bool fixture)
    {
        var folder = Path.Combine(Root, fixture ? "sdks/csharp/Orvano.Sdk.Tests" : "sdks/csharp/Orvano.Sdk");
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(Root, file).Replace('\\', '/');
            if (!relative.Contains("/bin/", StringComparison.Ordinal) && !relative.Contains("/obj/", StringComparison.Ordinal))
            {
                yield return (relative, File.ReadAllText(file));
            }
        }
    }

    /// <summary>A path with every <c>{name}</c> or <c>${expression}</c> part as <c>{}</c>.</summary>
    private static string NormalPath(string path) => Parameter().Replace(path, "{}");

    [GeneratedRegex(@"\$?\{[^{}]*(\([^()]*\))?[^{}]*\}")]
    private static partial Regex Parameter();

    [GeneratedRegex(@"(\bpublic\s+(?:required\s+|static\s+|override\s+)*[\w<>?,.\[\] ]+?\s)\w+(\s*(?:\{|=>|$))", RegexOptions.Multiline)]
    private static partial Regex MemberNames();

    [GeneratedRegex(@"\.\w+")]
    private static partial Regex MemberAccess();

    [GeneratedRegex(@"[A-Za-z_$][A-Za-z0-9_$]*")]
    private static partial Regex Identifier();

    /// <summary>Every string literal of TypeScript or Dart text: its content without quotes and escapes kept.</summary>
    private static List<string> StringLiterals(string text)
    {
        var literals = new List<string>();
        Scan(text, literal => literals.Add(literal), _ => { });
        return literals;
    }

    /// <summary>The identifiers of the code outside comments and string literals.</summary>
    private static HashSet<string> Identifiers(string text)
    {
        var code = new StringBuilder();
        Scan(text, _ => code.Append(' '), c => code.Append(c));
        return Identifier().Matches(code.ToString()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>A small scanner: comments are dropped, string literals go to one callback, code to the other.</summary>
    private static void Scan(string text, Action<string> literal, Action<char> code)
    {
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
            }
            else if (c is '"' or '\'' or '`')
            {
                var start = ++i;
                while (i < text.Length && text[i] != c)
                {
                    i += text[i] == '\\' ? 2 : 1;
                }

                literal(text[start..Math.Min(i, text.Length)]);
                i++;
            }
            else
            {
                code(c);
                i++;
            }
        }
    }
}
