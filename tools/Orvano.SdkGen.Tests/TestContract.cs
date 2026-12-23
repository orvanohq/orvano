using System.Text.Json.Nodes;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Model;

namespace Orvano.SdkGen.Tests;

/// <summary>The repo, the real contract and the fixture contract, plus helpers that change a copy of the fixture.</summary>
internal static class TestContract
{
    private static readonly Lazy<string> RootPath = new(FindRoot);

    /// <summary>The repo root: the folder that holds <c>Orvano.slnx</c>.</summary>
    public static string Root => RootPath.Value;

    public static string RealFolder => Path.Combine(Root, "contract");

    public static string FixtureFolder => Path.Combine(Root, "tools", "fixtures", "sdk-contract");

    public static string FixtureOpenApi => File.ReadAllText(Path.Combine(FixtureFolder, ContractReader.OpenApiFile));

    public static string FixtureEvents => File.ReadAllText(Path.Combine(FixtureFolder, ContractReader.EventsFile));

    public static string FixtureErrors => File.ReadAllText(Path.Combine(FixtureFolder, ContractReader.ErrorsFile));

    /// <summary>The CLI command map (spec 0070) that goes with the fixture or the real contract.</summary>
    public static string Map(bool fixture) =>
        File.ReadAllText(fixture ? Path.Combine(FixtureFolder, Cli.CommandMap.FileName) : Path.Combine(Root, GenerateCommand.CommandMapPath));

    /// <summary>The API reference's page map (spec 0099) that goes with the fixture or the real contract.</summary>
    public static string PageMap(bool fixture) =>
        File.ReadAllText(fixture ? Path.Combine(FixtureFolder, Reference.ReferenceMap.FileName) : Path.Combine(Root, GenerateCommand.ReferenceMapPath));

    public static ContractSet ReadReal() => Contract(ContractReader.Read(RealFolder, "contract"));

    public static ContractSet ReadFixture() => Contract(ContractReader.Read(FixtureFolder, GenerateCommand.FixtureFolder));

    /// <summary>The fixture document as a node tree, to change before reading it again.</summary>
    public static JsonObject FixtureDocument() => JsonNode.Parse(FixtureOpenApi)!.AsObject();

    /// <summary>Reads the fixture after <paramref name="change"/> ran on its document, and answers the problems.</summary>
    public static IReadOnlyList<ContractProblem> ReadChanged(Action<JsonObject> change, string? events = null, string? errors = null)
    {
        var document = FixtureDocument();
        change(document);
        return ContractReader.Read(document.ToJsonString(), events ?? FixtureEvents, errors ?? FixtureErrors).Problems;
    }

    /// <summary>Reads, models and renders the changed fixture without writing, and answers every problem.</summary>
    public static IReadOnlyList<ContractProblem> ProduceChanged(Action<JsonObject> change)
    {
        var document = FixtureDocument();
        change(document);
        var read = ContractReader.Read(document.ToJsonString(), FixtureEvents, FixtureErrors);
        if (read.Contract is null)
        {
            return read.Problems;
        }

        return GenerateCommand.Produce(read.Contract, "contract", fixture: true, [], Map(fixture: true), referenceText: PageMap(fixture: true)).Problems;
    }

    /// <summary>The model of every target for the fixture.</summary>
    public static IReadOnlyDictionary<string, TargetModel> FixtureModels()
    {
        var (targets, problems) = SdkModelBuilder.Build(ReadFixture(), "fixture/openapi.json");
        Assert.Empty(problems);
        return targets;
    }

    /// <summary>The operation at a path and method of a document.</summary>
    public static JsonObject Operation(JsonObject document, string path, string method) =>
        document["paths"]![path]![method]!.AsObject();

    public static JsonObject Schema(JsonObject document, string name) =>
        document["components"]!["schemas"]![name]!.AsObject();

    public static JsonObject Hint(JsonObject document, string path, string method) =>
        Operation(document, path, method)["x-orvano-sdk"]!.AsObject();

    public static JsonNode Parse(string json) => JsonNode.Parse(json)!;

    /// <summary>Asserts exactly one problem names the pointer, and that its message holds the text.</summary>
    public static void HasProblem(IReadOnlyList<ContractProblem> problems, string pointer, string text)
    {
        Assert.True(
            problems.Any(p => p.Pointer == pointer && p.Message.Contains(text, StringComparison.Ordinal)),
            $"Expected a problem at {pointer} saying '{text}'. Got:{Environment.NewLine}{string.Join(Environment.NewLine, problems)}");
    }

    private static ContractSet Contract(ContractReadResult read)
    {
        Assert.True(read.Contract is not null, string.Join(Environment.NewLine, read.Problems));
        return read.Contract!;
    }

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Orvano.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not find Orvano.slnx above " + AppContext.BaseDirectory);
    }
}
