using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// Every meter is made from its class's <c>MeterName</c> constant, as <c>meterFactory.Create(MeterName)</c>, and never
/// with <c>new Meter(...)</c>. <c>TelemetryMeterTests</c> compares those constants with the meters
/// <c>AddServiceDefaults</c> exports, so a meter made any other way would escape that check. Tests are not scanned.
/// </summary>
public sealed partial class MeterNameScanTests
{
    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Every_meter_in_the_server_is_made_from_its_meter_name_constant()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Where(path => MakesOtherMeter(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Make each meter with meterFactory.Create(MeterName), where MeterName is a const on its metrics class, so TelemetryMeterTests can check it is exported. Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("var meter = new Meter(\"Orvano.Storage\");")]
    [InlineData("var meter = new System.Diagnostics.Metrics.Meter(name);")]
    [InlineData("var meter = meterFactory.Create(\"Orvano.Storage\");")]
    [InlineData("var meter = factory.Create(new MeterOptions(\"Orvano.Storage\"));")]
    public void The_scan_catches_a_planted_meter(string source) => Assert.True(MakesOtherMeter(source));

    [Theory]
    [InlineData("var meter = meterFactory.Create(MeterName);")]
    [InlineData("var counter = meter.CreateCounter<long>(\"orvano.storage.files\");")]
    [InlineData("var builder = WebApplication.CreateBuilder(args);")]
    public void The_scan_leaves_the_convention_alone(string source) => Assert.False(MakesOtherMeter(source));

    internal static bool MakesOtherMeter(string source) =>
        NewMeter().IsMatch(source) || FactoryCreate().Matches(source).Any(m => m.Groups["argument"].Value != "MeterName");

    private static IEnumerable<string> SourceFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
        {
            yield return file;
        }

        foreach (var sub in Directory.EnumerateDirectories(directory).Where(d => !SkippedFolders.Contains(Path.GetFileName(d))))
        {
            foreach (var file in SourceFiles(sub))
            {
                yield return file;
            }
        }
    }

    [GeneratedRegex(@"\bnew\s+(System\.Diagnostics\.Metrics\.)?Meter\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex NewMeter();

    [GeneratedRegex(@"\b\w*[Ff]actory\.Create\((?<argument>[^)]*)\)", RegexOptions.CultureInvariant)]
    private static partial Regex FactoryCreate();
}
