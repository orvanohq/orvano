using Orvano.SdkGen.Cli;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Model;
using Orvano.SdkGen.Output;
using Orvano.SdkGen.Reference;
using Orvano.SdkGen.Targets;

namespace Orvano.SdkGen;

/// <summary>The arguments of <c>generate</c>.</summary>
/// <param name="Check">Compare only, write nothing.</param>
/// <param name="Fixture">Read the fixture contract and write the fixture folders.</param>
/// <param name="Targets">The targets to run; empty means every target.</param>
/// <param name="Root">The repo root.</param>
internal sealed record GenerateOptions(bool Check, bool Fixture, IReadOnlyList<string> Targets, string Root);

/// <summary>
/// <c>generate [--check] [--fixture] [--target &lt;id&gt;]... [--root &lt;dir&gt;]</c> (spec 0015, "The command"). Arguments are
/// parsed by hand, as <c>ContractCommand</c> does, so a usage error exits 2.
/// </summary>
internal static class GenerateCommand
{
    public const string Usage = "Usage: Orvano.SdkGen generate [--check] [--fixture] [--target <id>]... [--root <dir>]";
    public const string ContractFolder = "contract";
    public const string FixtureFolder = "tools/fixtures/sdk-contract";

    /// <summary>The command map of the real contract (spec 0070); the fixture's sits beside its contract.</summary>
    public const string CommandMapPath = "cli/" + CommandMap.FileName;

    /// <summary>The API reference's page map (spec 0099); the fixture's sits beside its contract.</summary>
    public const string ReferenceMapPath = "website/" + ReferenceMap.FileName;

    /// <summary>Runs the command and answers the exit code.</summary>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var options = Parse(args);
        if (options is null)
        {
            stderr.WriteLine(Usage);
            return 2;
        }

        var unknown = options.Targets.FirstOrDefault(t => TargetTable.Find(t) is null);
        if (unknown is not null)
        {
            stderr.WriteLine($"Unknown target {unknown}. Targets: {string.Join(", ", TargetTable.All.Select(t => t.Id))}.");
            stderr.WriteLine(Usage);
            return 2;
        }

        var folder = options.Fixture ? FixtureFolder : ContractFolder;
        var contractPath = Path.Combine(options.Root, folder.Replace('/', Path.DirectorySeparatorChar));
        if (!ContractReader.Exists(contractPath))
        {
            stderr.WriteLine($"No contract at {Path.GetFullPath(contractPath)}. Run from the repo root or pass --root.");
            stderr.WriteLine(Usage);
            return 2;
        }

        var mapDisplay = options.Fixture ? folder + "/" + CommandMap.FileName : CommandMapPath;
        var mapPath = Path.Combine(options.Root, mapDisplay.Replace('/', Path.DirectorySeparatorChar));
        var mapText = File.Exists(mapPath) ? File.ReadAllText(mapPath) : null;
        var referenceDisplay = options.Fixture ? folder + "/" + ReferenceMap.FileName : ReferenceMapPath;
        var referencePath = Path.Combine(options.Root, referenceDisplay.Replace('/', Path.DirectorySeparatorChar));
        var referenceText = File.Exists(referencePath) ? File.ReadAllText(referencePath) : null;
        var (sets, problems) = Produce(contractPath, folder, options.Fixture, options.Targets, mapText, mapDisplay, referenceText, referenceDisplay);
        if (problems.Count > 0)
        {
            foreach (var problem in problems)
            {
                stderr.WriteLine(problem);
            }

            return 1;
        }

        var foreign = OutputWriter.ForeignFiles(options.Root, sets);
        if (foreign.Count > 0)
        {
            foreach (var line in foreign)
            {
                stderr.WriteLine(line);
            }

            return 1;
        }

        if (!options.Check)
        {
            OutputWriter.Write(options.Root, sets, stdout);
            return 0;
        }

        var drift = OutputWriter.Check(options.Root, sets);
        if (drift.Count == 0)
        {
            stdout.WriteLine("The SDKs are current.");
            return 0;
        }

        foreach (var line in drift)
        {
            stderr.WriteLine(line);
        }

        stderr.WriteLine("Run: dotnet run --project tools/Orvano.SdkGen -- generate" + (options.Fixture ? " --fixture" : ""));
        return 1;
    }

    /// <summary>Reads, models and renders, writing nothing. Answers the file sets of the chosen targets, or every problem.</summary>
    public static (IReadOnlyList<FileSet> Sets, IReadOnlyList<ContractProblem> Problems) Produce(
        string contractPath, string displayFolder, bool fixture, IReadOnlyList<string> targetIds, string? mapText = null, string mapFile = CommandMapPath,
        string? referenceText = null, string referenceFile = ReferenceMapPath)
    {
        var read = ContractReader.Read(contractPath, displayFolder);
        if (read.Contract is null)
        {
            return ([], read.Problems);
        }

        return Produce(read.Contract, displayFolder, fixture, targetIds, mapText, mapFile, referenceText, referenceFile);
    }

    /// <summary>Models and renders a contract that was read.</summary>
    public static (IReadOnlyList<FileSet> Sets, IReadOnlyList<ContractProblem> Problems) Produce(
        ContractSet contract, string displayFolder, bool fixture, IReadOnlyList<string> targetIds, string? mapText = null, string mapFile = CommandMapPath,
        string? referenceText = null, string referenceFile = ReferenceMapPath)
    {
        var openApiFile = displayFolder + "/" + ContractReader.OpenApiFile;
        var (models, problems) = SdkModelBuilder.Build(contract, openApiFile);
        var all = new List<ContractProblem>(problems);
        var sets = new List<FileSet>();
        var chosen = TargetTable.All.Where(t => targetIds.Count == 0 || targetIds.Contains(t.Id)).ToList();
        CliModel? cli = null;
        if (chosen.Any(TargetTable.UsesCommandMap))
        {
            (cli, var cliProblems) = BuildCli(models["cli"], mapText, mapFile, openApiFile);
            all.AddRange(cliProblems);
        }

        foreach (var spec in chosen)
        {
            switch (spec.Language)
            {
                case Language.TypeScript:
                case Language.Dart:
                    var (files, targetProblems) = spec.Language == Language.TypeScript
                        ? TypeScriptTarget.Render(models[spec.Id], fixture, openApiFile)
                        : DartTarget.Render(models[spec.Id], fixture, openApiFile);
                    all.AddRange(targetProblems);
                    sets.Add(files);
                    break;
                case Language.CSharpSdk:
                    var (csFiles, csProblems) = CSharpSdkTarget.Render(models[spec.Id], fixture, openApiFile);
                    all.AddRange(csProblems);
                    sets.Add(csFiles);
                    break;
                case Language.CSharp when cli is not null:
                    sets.Add(CSharpCliTarget.Render(spec, cli, fixture));
                    break;
                case Language.Markdown when cli is not null:
                    sets.Add(MarkdownCliTarget.Render(spec, cli, fixture));
                    break;
                case Language.Reference:
                    var (reference, referenceProblems) = referenceText is null
                        ? (null, [new ContractProblem(referenceFile, "", "The API reference map is missing.")])
                        : ReferenceMap.Read(referenceText, referenceFile);
                    all.AddRange(referenceProblems);
                    if (reference is not null)
                    {
                        var (pages, pageProblems) = MarkdownReferenceTarget.Render(spec, contract, reference, fixture, openApiFile);
                        all.AddRange(pageProblems);
                        sets.Add(pages);
                    }

                    break;
            }
        }

        var distinct = all.Distinct().ToList();
        return distinct.Count > 0 ? ([], distinct) : (sets, []);
    }

    /// <summary>Reads the command map and places every management operation of the model (spec 0070).</summary>
    private static (CliModel? Model, IReadOnlyList<ContractProblem> Problems) BuildCli(TargetModel management, string? mapText, string mapFile, string openApiFile)
    {
        if (mapText is null)
        {
            return (null, [new ContractProblem(mapFile, "", "The command map is missing.")]);
        }

        var (map, mapProblems) = CommandMap.Read(mapText, mapFile);
        return map is null ? (null, mapProblems) : CliModelBuilder.Build([.. management.Operations.OrderBy(o => o.Position)], management.Schemas, map, openApiFile);
    }

    /// <summary>Reads the arguments; null means a usage error.</summary>
    public static GenerateOptions? Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0 || args[0] != "generate")
        {
            return null;
        }

        var check = false;
        var fixture = false;
        string? root = null;
        var targets = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--check" when !check:
                    check = true;
                    break;
                case "--fixture" when !fixture:
                    fixture = true;
                    break;
                case "--target" when i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]):
                    targets.Add(args[++i]);
                    break;
                case "--root" when root is null && i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]):
                    root = args[++i];
                    break;
                default:
                    return null;
            }
        }

        return new GenerateOptions(check, fixture, targets, Path.GetFullPath(root ?? "."));
    }
}
