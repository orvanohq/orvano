using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Model;
using Orvano.SdkGen.Output;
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

        var (sets, problems) = Produce(contractPath, folder, options.Fixture, options.Targets);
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
        string contractPath, string displayFolder, bool fixture, IReadOnlyList<string> targetIds)
    {
        var read = ContractReader.Read(contractPath, displayFolder);
        if (read.Contract is null)
        {
            return ([], read.Problems);
        }

        return Produce(read.Contract, displayFolder, fixture, targetIds);
    }

    /// <summary>Models and renders a contract that was read.</summary>
    public static (IReadOnlyList<FileSet> Sets, IReadOnlyList<ContractProblem> Problems) Produce(
        ContractSet contract, string displayFolder, bool fixture, IReadOnlyList<string> targetIds)
    {
        var openApiFile = displayFolder + "/" + ContractReader.OpenApiFile;
        var (models, problems) = SdkModelBuilder.Build(contract, openApiFile);
        var all = new List<ContractProblem>(problems);
        var sets = new List<FileSet>();
        foreach (var spec in TargetTable.All.Where(t => targetIds.Count == 0 || targetIds.Contains(t.Id)))
        {
            var (files, targetProblems) = spec.Language == Language.TypeScript
                ? TypeScriptTarget.Render(models[spec.Id], fixture, openApiFile)
                : DartTarget.Render(models[spec.Id], fixture, openApiFile);
            all.AddRange(targetProblems);
            sets.Add(files);
        }

        var distinct = all.Distinct().ToList();
        return distinct.Count > 0 ? ([], distinct) : (sets, []);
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
