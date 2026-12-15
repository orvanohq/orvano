using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// Only <c>RequestTelemetry</c> may make a <c>TenantLogProject</c> (spec 0093, AC-5): it sets the request's project on
/// the tenant log entry, the span, the request metric and the log scope together, so a maker anywhere else would give
/// the log stream a project that the telemetry does not carry.
/// </summary>
public sealed partial class TenantLogProjectAllowListTests
{
    private const string AllowedFile = "server/src/Orvano.Infrastructure/Api/Requests/RequestTelemetry.cs";

    [Fact]
    public void Only_request_telemetry_makes_the_tenant_log_project()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "server", "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal))
            .Where(path => path != AllowedFile)
            .Where(path => MakesTheProject(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only RequestTelemetry.SetProject may make TenantLogProject (spec 0093). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("context.Features.Set(new TenantLogProject(projectId));")]
    [InlineData("context.Features.Set(new Requests.TenantLogProject(projectId, Guest: true));")]
    [InlineData("TenantLogProject project = new(projectId);")]
    [InlineData("context.Features.Set<TenantLogProject>(made);")]
    public void The_scan_catches_a_planted_maker(string source) => Assert.True(MakesTheProject(source));

    [Theory]
    [InlineData("if (context.Features.Get<TenantLogProject>() is not { } project)")]
    [InlineData("public sealed record TenantLogProject(ProjectId ProjectId, bool Guest = false);")]
    [InlineData("RequestTelemetry.SetProject(context, found.ProjectId);")]
    public void The_scan_leaves_readers_alone(string source) => Assert.False(MakesTheProject(source));

    [Fact]
    public void The_allowed_file_exists_and_makes_it()
    {
        var path = Path.Combine(RepoProjects.FindRepoRoot(), AllowedFile);
        Assert.True(File.Exists(path), $"{AllowedFile} is on the allow list but does not exist.");
        Assert.True(MakesTheProject(File.ReadAllText(path)), $"{AllowedFile} is on the allow list but makes no TenantLogProject.");
    }

    internal static bool MakesTheProject(string source) => Maker().IsMatch(source);

    [GeneratedRegex(@"new\s+(?:[\w.]+\.)?TenantLogProject\s*\(|\bTenantLogProject\s+\w+\s*=\s*new\s*\(|Features\.Set\s*<\s*(?:[\w.]+\.)?TenantLogProject\s*>", RegexOptions.CultureInvariant)]
    private static partial Regex Maker();
}
