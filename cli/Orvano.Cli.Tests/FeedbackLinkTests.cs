using System.Text.RegularExpressions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Tests;

/// <summary>
/// Spec 0102, AC-1 and AC-2: there is one address for problems and ideas, every surface names it, and the page behind it
/// starts from a form.
/// </summary>
public sealed partial class FeedbackLinkTests
{
    private static readonly string Root = RepoRoot();

    private static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Orvano.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repo root above the test folder.");
        }

        return root;
    }

    private static string Read(string path) => File.ReadAllText(Path.Combine(Root, path)).ReplaceLineEndings("\n");

    /// <summary>An address of the repository's issues; one that names a single issue (<c>/issues/84</c>) is not a place to report.</summary>
    [GeneratedRegex(@"https://github\.com/orvanohq/orvano/issues(?!/\d)[^\s)""'`<>\]]*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex IssuesAddress();

    [Theory]
    [InlineData("README.md")]
    [InlineData("CONTRIBUTING.md")]
    [InlineData("website/src/content/docs/docs/start/feedback.mdx")]
    [InlineData("console/src/feedback/feedback.ts")]
    [InlineData(".github/scripts/release-notes.sh")]
    public void A_surface_names_the_one_address(string path)
    {
        Assert.Contains(CliText.FeedbackUrl, Read(path), StringComparison.Ordinal);
    }

    [Fact]
    public void No_page_or_screen_names_another_address()
    {
        string[] folders = ["website/src", "console/src", "skills", "templates", "cli/Orvano.Cli"];
        string[] extensions = [".md", ".mdx", ".ts", ".tsx", ".astro", ".cs", ".tmpl"];
        var files = folders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Root, folder), "*", SearchOption.AllDirectories))
            .Select(file => Path.GetRelativePath(Root, file).Replace('\\', '/'))
            .Where(file => extensions.Contains(Path.GetExtension(file)))
            .Where(file => !file.Contains("/bin/", StringComparison.Ordinal) && !file.Contains("/obj/", StringComparison.Ordinal) && !file.Contains("/node_modules/", StringComparison.Ordinal))
            .Concat(["README.md", "CONTRIBUTING.md", "SECURITY.md", ".github/scripts/release-notes.sh"]);

        var others = files.SelectMany(file => IssuesAddress().Matches(Read(file)).Select(match => (File: file, Address: match.Value.TrimEnd('.'))))
            .Where(found => found.Address != CliText.FeedbackUrl)
            .Select(found => $"{found.File}: {found.Address}");

        Assert.Empty(others);
    }

    [Fact]
    public void An_issue_starts_from_a_form_with_a_label_that_exists()
    {
        var config = Read(".github/ISSUE_TEMPLATE/config.yml");
        Assert.Contains("blank_issues_enabled: false", config, StringComparison.Ordinal);
        Assert.Contains("https://github.com/orvanohq/orvano/security/advisories/new", config, StringComparison.Ordinal);

        // The chooser's link to the known gaps goes to a file, so it must exist.
        const string Blob = "https://github.com/orvanohq/orvano/blob/main/";
        var at = config.IndexOf(Blob, StringComparison.Ordinal) + Blob.Length;
        Assert.True(File.Exists(Path.Combine(Root, config[at..config.IndexOf('\n', at)].Trim())));

        // GitHub's own default labels, so no setting is needed; an unknown one would be dropped in silence.
        Assert.Contains("labels: [bug]", Read(".github/ISSUE_TEMPLATE/problem.yml"), StringComparison.Ordinal);
        Assert.Contains("labels: [enhancement]", Read(".github/ISSUE_TEMPLATE/idea.yml"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_problem_form_asks_for_what_helps_and_warns_about_secrets()
    {
        var form = Read(".github/ISSUE_TEMPLATE/problem.yml");

        foreach (var text in new[] { "Orvano version", "What happened?", "How can we see it too?", "orvano server status", "Take out your domain, email addresses", "`orl_`, `ora_`, `ork_`, `ors_`" })
        {
            Assert.Contains(text, form, StringComparison.Ordinal);
        }
    }
}
