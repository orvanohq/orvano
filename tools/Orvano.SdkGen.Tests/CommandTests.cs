using System.Text;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Targets;
using static Orvano.SdkGen.Tests.TestContract;

namespace Orvano.SdkGen.Tests;

/// <summary>
/// The command end to end in a temp root that holds a copy of the fixture contract: writing, determinism, drift, the
/// owned folders and the header guard (spec 0015, AC-1, AC-2, AC-3, AC-16, AC-22).
/// </summary>
public sealed class CommandTests : IDisposable
{
    private const string WidgetTs = "sdks/ts/orvano/test/fixture/generated/client/services/widget.ts";
    private readonly string _root = Directory.CreateTempSubdirectory("sdkgen-").FullName;

    public CommandTests()
    {
        var contract = Path.Combine(_root, GenerateCommand.FixtureFolder);
        Directory.CreateDirectory(contract);
        foreach (var file in new[] { ContractReader.OpenApiFile, ContractReader.EventsFile, ContractReader.ErrorsFile, Cli.CommandMap.FileName, Reference.ReferenceMap.FileName })
        {
            File.Copy(Path.Combine(FixtureFolder, file), Path.Combine(contract, file));
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private (int Exit, string Out, string Err) Run(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = GenerateCommand.Run(["generate", "--fixture", "--root", _root, .. args], stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private string Full(string relative) => Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private Dictionary<string, byte[]> Snapshot() =>
        Directory.EnumerateFiles(Full("sdks"), "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(_root, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal);

    [Fact]
    public void Generating_twice_gives_the_same_bytes_and_check_passes()
    {
        var first = Run();
        var before = Snapshot();
        var second = Run();
        var after = Snapshot();
        var check = Run("--check");

        Assert.Equal(0, first.Exit);
        Assert.Contains("wrote " + WidgetTs, first.Out, StringComparison.Ordinal);
        Assert.Equal(0, second.Exit);
        Assert.Contains("unchanged " + WidgetTs, second.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("wrote ", second.Out, StringComparison.Ordinal);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        Assert.All(before, f => Assert.Equal(f.Value, after[f.Key]));
        Assert.Equal(0, check.Exit);
        Assert.Equal("The SDKs are current." + Environment.NewLine, check.Out);
    }

    [Fact]
    public void Check_writes_nothing_and_names_a_missing_file()
    {
        var check = Run("--check");

        Assert.Equal(1, check.Exit);
        Assert.False(Directory.Exists(Full("sdks")));
        Assert.Contains(WidgetTs + " is missing.", check.Err, StringComparison.Ordinal);
        Assert.EndsWith("Run: dotnet run --project tools/Orvano.SdkGen -- generate --fixture" + Environment.NewLine, check.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void A_changed_summary_is_drift_with_the_file_and_line()
    {
        Run();
        var openApi = Full(GenerateCommand.FixtureFolder + "/openapi.json");
        File.WriteAllText(openApi, File.ReadAllText(openApi).Replace("Get one widget.", "Fetch one widget.", StringComparison.Ordinal));
        var lines = File.ReadAllLines(Full(WidgetTs)).ToList();
        var expectedLine = lines.FindIndex(l => l.Contains("Get one widget.", StringComparison.Ordinal)) + 1;

        var check = Run("--check");

        Assert.Equal(1, check.Exit);
        Assert.Contains($"{WidgetTs} is out of date (first difference at line {expectedLine}).", check.Err, StringComparison.Ordinal);
        Assert.Equal(0, Run().Exit);
        Assert.Contains("Fetch one widget.", File.ReadAllText(Full(WidgetTs)), StringComparison.Ordinal);
    }

    [Fact]
    public void An_extra_generated_file_is_drift_and_is_removed()
    {
        Run();
        var extra = "sdks/ts/orvano/test/fixture/generated/client/services/old/stale.ts";
        Directory.CreateDirectory(Path.GetDirectoryName(Full(extra))!);
        File.WriteAllText(Full(extra), TemplateRenderer.Header + "\nexport {};\n");

        var check = Run("--check");
        var write = Run();

        Assert.Equal(1, check.Exit);
        Assert.Contains(extra + " is no longer generated.", check.Err, StringComparison.Ordinal);
        Assert.Contains("removed " + extra, write.Out, StringComparison.Ordinal);
        Assert.False(File.Exists(Full(extra)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Full(extra))));
        Assert.Equal(0, Run("--check").Exit);
    }

    [Fact]
    public void A_hand_written_file_in_an_owned_folder_stops_the_run_and_stays()
    {
        Run();
        var mine = "sdks/dart/orvano/test/fixture/generated/client/mine.dart";
        File.WriteAllText(Full(mine), "// Mine.\n");
        File.WriteAllText(Full(WidgetTs), TemplateRenderer.Header + "\n// changed\n");

        var write = Run();

        Assert.Equal(1, write.Exit);
        Assert.Contains($"{mine} is not a generated file. Move it out of sdks/dart/orvano/test/fixture/generated/client/.", write.Err, StringComparison.Ordinal);
        Assert.Equal("// Mine.\n", File.ReadAllText(Full(mine)));
        Assert.Equal(TemplateRenderer.Header + "\n// changed\n", File.ReadAllText(Full(WidgetTs)));
    }

    [Fact]
    public void Nothing_is_written_outside_the_owned_folders()
    {
        var outside = Full("sdks/ts/orvano/src/index.ts");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "hand written\n");

        Run();

        var owned = TargetTable.All.Select(t => t.OwnedFolder(fixture: true)).ToList();
        Assert.All(Snapshot().Keys.Where(k => k != "sdks/ts/orvano/src/index.ts"),
            path => Assert.Contains(owned, folder => path.StartsWith(folder, StringComparison.Ordinal)));
        Assert.Equal("hand written\n", File.ReadAllText(outside));
    }

    [Fact]
    public void One_target_writes_only_its_folder()
    {
        var result = Run("--target", "dart-server");

        Assert.Equal(0, result.Exit);
        Assert.All(Snapshot().Keys, path => Assert.StartsWith("sdks/dart/orvano/test/fixture/generated/server/", path, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_file_keeps_the_byte_rules()
    {
        Run();

        foreach (var (path, bytes) in Snapshot())
        {
            Assert.False(bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }), $"{path} has a byte order mark.");
            var text = Encoding.UTF8.GetString(bytes);
            Assert.StartsWith(TemplateRenderer.Header + "\n", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
            Assert.EndsWith("\n", text, StringComparison.Ordinal);
            Assert.False(text.EndsWith("\n\n", StringComparison.Ordinal), $"{path} ends with a blank line.");
            Assert.DoesNotContain(" \n", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\n\n\n", text, StringComparison.Ordinal);
            Assert.DoesNotContain(_root, text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData]
    [InlineData("build")]
    [InlineData("generate", "--check", "--check")]
    [InlineData("generate", "--target")]
    [InlineData("generate", "--root")]
    [InlineData("generate", "--verbose")]
    public void A_usage_error_exits_2(params string[] args)
    {
        var stderr = new StringWriter();

        var exit = GenerateCommand.Run(args, TextWriter.Null, stderr);

        Assert.Equal(2, exit);
        Assert.Contains(GenerateCommand.Usage, stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_target_exits_2_and_lists_the_targets()
    {
        var result = Run("--target", "go-client");

        Assert.Equal(2, result.Exit);
        Assert.Contains("Unknown target go-client. Targets: ts-client, ts-server, ts-management, dart-client, dart-server, cli, cs-server, cli-docs, api-docs.", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void A_root_without_a_contract_exits_2()
    {
        var stderr = new StringWriter();

        var exit = GenerateCommand.Run(["generate", "--root", _root], TextWriter.Null, stderr);

        Assert.Equal(2, exit);
        Assert.Contains("No contract at", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Run from the repo root or pass --root.", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_line_of_the_first_difference_counts_from_one()
    {
        Assert.Equal(1, Output.OutputWriter.FirstDifferentLine("abc"u8, "abd"u8));
        Assert.Equal(3, Output.OutputWriter.FirstDifferentLine("a\nb\nc"u8, "a\nb\nd"u8));
        Assert.Equal(2, Output.OutputWriter.FirstDifferentLine("a\n"u8, "a\nb"u8));
    }
}
