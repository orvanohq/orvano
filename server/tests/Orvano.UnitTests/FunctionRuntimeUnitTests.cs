using System.Text.RegularExpressions;
using Orvano.Modules.Functions;
using Orvano.Wire.Functions;

namespace Orvano.UnitTests;

/// <summary>The runtime catalog, its images and the Functions settings (spec 0055, AC-1, AC-2 and AC-7).</summary>
public sealed partial class FunctionRuntimeUnitTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Orvano.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not find Orvano.slnx.");
    }

    public static TheoryData<string> Runtimes() => [.. FunctionRuntimes.All.Select(r => r.Id)];

    [Theory]
    [MemberData(nameof(Runtimes))]
    public void Each_runtime_image_starts_from_one_digest_pinned_upstream_image_of_its_major(string id)
    {
        var runtime = FunctionRuntimes.Find(id)!;
        var dockerfile = File.ReadAllLines(Path.Combine(RepoRoot(), "deploy", $"orvano-runtime-{id}.Dockerfile"));
        var from = Assert.Single(dockerfile, l => l.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase));
        var reference = from["FROM ".Length..].Trim();

        var match = Pinned().Match(reference);
        Assert.True(match.Success, $"{id}: the FROM line must name a tag and an @sha256 digest: {reference}");
        var (image, tag) = (match.Groups["image"].Value, match.Groups["tag"].Value);
        switch (id)
        {
            case "node22":
                Assert.Equal("node", image);
                var node = NodeTag().Match(tag);
                Assert.True(node.Success, tag);
                Assert.Equal(runtime.Version, node.Groups["major"].Value);
                Assert.True(int.Parse(node.Groups["minor"].Value, System.Globalization.CultureInfo.InvariantCulture) >= 21, "Node 22.21 or newer reads the proxy variables.");
                break;
            case "dart3":
                Assert.Equal("dart", image);
                Assert.Matches(@"^3\.\d+\.\d+$", tag);
                Assert.StartsWith(runtime.Version + ".", tag, StringComparison.Ordinal);
                break;
            case "dotnet10":
                Assert.Equal("mcr.microsoft.com/dotnet/sdk", image);
                Assert.Matches(@"^10\.0\.\d+-noble$", tag);
                Assert.StartsWith(runtime.Version + ".", tag, StringComparison.Ordinal);
                break;
            default:
                Assert.Fail($"No rule for {id}.");
                break;
        }

        // AC-2: no VOLUME, ENTRYPOINT or USER; the sandbox forces the user and the commands.
        Assert.DoesNotContain(dockerfile, l => Regex.IsMatch(l, @"^\s*(VOLUME|ENTRYPOINT|USER)\b", RegexOptions.IgnoreCase));
        Assert.Contains(dockerfile, l => l.Contains($"dev.orvano.runtime={id}", StringComparison.Ordinal) || l.Contains($"dev.orvano.runtime=\"{id}\"", StringComparison.Ordinal));
    }

    [Fact]
    public void The_catalog_names_three_runtimes_and_their_images()
    {
        Assert.Equal(["node22", "dart3", "dotnet10"], FunctionRuntimes.All.Select(r => r.Id));
        Assert.All(FunctionRuntimes.All, r =>
        {
            Assert.Equal(["/opt/orvano/bin/build"], r.BuildCommand);
            Assert.Equal(["/opt/orvano/bin/start"], r.StartCommand);
            Assert.Equal($"ghcr.io/orvanohq/orvano-runtime-{r.Id}:1.2.3", r.Reference("ghcr.io/orvanohq", "1.2.3"));
        });
        Assert.DoesNotContain("+", FunctionRuntimes.ReleaseVersion, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ghcr.io/orvanohq", true)]
    [InlineData("orvano-dev", true)]
    [InlineData("registry.example.com/team/sub", true)]
    [InlineData("localhost:5000/orvano", false)]
    [InlineData("Ghcr.io/orvanohq", false)]
    [InlineData("ghcr.io/orvanohq:1", false)]
    [InlineData("ghcr.io/orvanohq/", false)]
    [InlineData("", false)]
    public void A_registry_is_lowercase_path_components_with_no_port_or_tag(string registry, bool valid) =>
        Assert.Equal(valid, FunctionRuntimes.IsValidRegistry(registry));

    [Fact]
    public void Settings_above_the_executor_maximums_or_out_of_range_name_the_setting()
    {
        var fine = new FunctionsOptions();
        Assert.Empty(FunctionsOptionsValidator.Check(fine));

        var bad = new FunctionsOptions();
        bad.Builds.MemoryMb = 8192;
        bad.Builds.Timeout = TimeSpan.FromHours(1);
        bad.Runtimes.Registry = "Bad Registry";
        bad.SourcePath = "relative/path";
        bad.Calls.BodyTimeout = TimeSpan.FromSeconds(4);
        var errors = FunctionsOptionsValidator.Check(bad);
        Assert.Contains(errors, e => e.Contains("Functions:Builds:MemoryMb", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Functions:Builds:Timeout", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Functions:Runtimes:Registry", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Functions:SourcePath", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Functions:Calls:BodyTimeout", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"^(?<image>[a-z0-9./-]+):(?<tag>[A-Za-z0-9._-]+)@sha256:[a-f0-9]{64}$")]
    private static partial Regex Pinned();

    [GeneratedRegex(@"^(?<major>\d+)\.(?<minor>\d+)\.\d+-trixie-slim$")]
    private static partial Regex NodeTag();
}
