using System.Text.RegularExpressions;
using Orvano.Modules.Ai.Docs;
using Orvano.Wire.Mcp;

namespace Orvano.UnitTests;

/// <summary>Spec 0069, AC-8, AC-11 and AC-12: the docs built into the server, their conversion and their search.</summary>
public sealed partial class DocsPackTests
{
    private const string Base = "https://orvano.dev";

    private static readonly DocsPack Real = new(() => DocsFiles.Embedded(typeof(DocsPack).Assembly), Base);

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orvano.slnx")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }

    private static DocPageContent Convert(string text, string path = "start/page.mdx",
        Dictionary<string, string>? samples = null, Dictionary<string, string>? starters = null) =>
        MdxConverter.Convert(path, text, f => samples?.GetValueOrDefault(f), f => starters?.GetValueOrDefault(f));

    // covers: AC-8
    [Fact]
    public void Every_page_converts_cleanly_and_the_pack_matches_the_site()
    {
        var root = Path.Combine(RepoRoot(), "website", "src", "content", "docs", "docs");
        var files = Directory.GetFiles(root, "*.mdx", SearchOption.AllDirectories);
        Assert.Equal(files.Length, Real.Pages.Count);
        Assert.InRange(Real.Pages.Count, 1, McpResources.MaxDocEntries);
        Assert.Empty(Real.Pages.SelectMany(p => p.Content.Problems));
        Assert.Equal(Real.Pages.Count, Real.Pages.Select(p => p.Content.Slug).Distinct(StringComparer.Ordinal).Count());
        Assert.All(Real.Pages, p =>
        {
            Assert.True(McpResources.IsSlug(p.Content.Slug), p.Content.Slug);
            Assert.NotEmpty(p.Content.Title);
            Assert.StartsWith($"# {p.Content.Title}\n", p.Content.Markdown, StringComparison.Ordinal);
            Assert.DoesNotMatch(@"(?m)^import\s", OutsideFences(p.Content.Markdown));
            Assert.DoesNotContain("{/*", OutsideFences(p.Content.Markdown), StringComparison.Ordinal);
            Assert.DoesNotContain("](/docs/", OutsideFences(p.Content.Markdown), StringComparison.Ordinal);
        });
        Assert.Equal([.. Real.Pages.Select(p => p.Content.Slug).Order(StringComparer.Ordinal)], Real.Pages.Select(p => p.Content.Slug));
    }

    // covers: spec 0099, AC-25
    [Fact]
    public void Every_link_in_the_pack_names_a_page_it_holds_or_the_docs_site()
    {
        var links = Real.Pages.SelectMany(p => PackLink().Matches(OutsideFences(p.Content.Markdown)).Select(m => (From: p.Content.Slug, To: m.Groups["slug"].Value))).ToList();
        Assert.NotEmpty(links);
        Assert.DoesNotContain(links, l => Real.Find(l.To) is null);
        Assert.Contains("](https://orvano.dev/docs/cli/commands/)", Real.Find("cli/reference")!.Content.Markdown, StringComparison.Ordinal);
    }

    // covers: spec 0099, AC-25
    [Fact]
    public void A_link_to_a_page_outside_the_pack_goes_to_the_docs_site()
    {
        var page = MdxConverter.Convert("start/x.mdx", "---\ntitle: X\n---\nSee [rows](/docs/api/reference/client/rows/#rowcreate) and [`a.b`](/docs/api/errors/#db.row_not_found).\n",
            _ => null, _ => null, slug => slug == "api/errors" ? null : DocsPack.UrlOf(Base, slug));
        Assert.Empty(page.Problems);
        Assert.Contains("[rows](https://orvano.dev/docs/api/reference/client/rows/#rowcreate)", page.Markdown, StringComparison.Ordinal);
        Assert.Contains("[`a.b`](orvano://docs/api/errors#db.row_not_found)", page.Markdown, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\]\(orvano://docs/(?<slug>[^)#]+)", RegexOptions.CultureInvariant)]
    private static partial Regex PackLink();

    // covers: AC-8
    [Fact]
    public void A_sample_and_a_starter_become_code_blocks_with_the_files_text()
    {
        var mcp = Real.Find("start/mcp");
        Assert.NotNull(mcp);
        Assert.Equal("orvano://docs/start/mcp", mcp.Uri);
        Assert.Equal("https://orvano.dev/docs/start/mcp/", mcp.Url);
        Assert.Equal("https://orvano.dev/docs/", Real.Find("index")!.Url);

        var page = Convert("""
            ---
            title: A page
            description: "What it is."
            sidebar:
              title: ignored
            ---
            import Sample from "../../components/Sample.astro";

            Text before.

            <Sample file="typescript/a.ts" title="a.ts" />

            <Starter runtime="node22" file="index.js" />
            """, samples: new() { ["typescript/a.ts"] = "const a = 1;\n" }, starters: new() { ["node22/template/index.js"] = "export default 1;\n" });
        Assert.Empty(page.Problems);
        Assert.Equal("A page", page.Title);
        Assert.Equal("What it is.", page.Description);
        Assert.Equal("""
            # A page

            What it is.

            Text before.

            `a.ts`

            ```ts
            const a = 1;
            ```

            `node22/index.js`

            ```js
            export default 1;
            ```

            """.Replace("\r\n", "\n", StringComparison.Ordinal), page.Markdown);
    }

    // covers: AC-8
    [Fact]
    public void Links_asides_comments_and_fences_convert_as_the_spec_says()
    {
        var page = Convert("""
            ---
            title: Links
            ---
            See [the MCP page](/docs/start/mcp/), [its tools](/docs/start/mcp/#tools), [home](/docs/) and [below](#the-end).
            Inline code keeps `[x](/docs/start/mcp/)` and `<Sample />` as written.
            {/* a comment */}
            {/* a comment
            over lines */}
            :::note
            Mind [this](#the-end).
            :::
            :::tip[Good to know]
            A tip.
            :::

            ```mdx
            <Sample file="x" />
            [in a fence](/docs/start/mcp/)
            ```

            ## The end
            """, path: "start/links.mdx");
        Assert.Empty(page.Problems);
        Assert.Contains("[the MCP page](orvano://docs/start/mcp)", page.Markdown, StringComparison.Ordinal);
        Assert.Contains("[its tools](orvano://docs/start/mcp#tools)", page.Markdown, StringComparison.Ordinal);
        Assert.Contains("[home](orvano://docs/index)", page.Markdown, StringComparison.Ordinal);
        Assert.Contains("[below](orvano://docs/start/links#the-end)", page.Markdown, StringComparison.Ordinal);
        Assert.Contains("`[x](/docs/start/mcp/)` and `<Sample />`", page.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("comment", page.Markdown, StringComparison.Ordinal);
        Assert.Contains("> **Note:**\n> Mind [this](orvano://docs/start/links#the-end).\n", page.Markdown, StringComparison.Ordinal);
        Assert.Contains("> **Good to know:**\n> A tip.\n", page.Markdown, StringComparison.Ordinal);
        Assert.Contains("<Sample file=\"x\" />\n[in a fence](/docs/start/mcp/)\n", page.Markdown, StringComparison.Ordinal);
    }

    // covers: AC-8
    [Theory]
    [InlineData("---\ntitle: X\n---\n<Tabs>\n", "Tabs")]
    [InlineData("---\ntitle: X\n---\n<Sample\n  file=\"a.ts\" />\n", "Sample")]
    [InlineData("---\ntitle: |\n  X\n---\nText\n", "block scalar")]
    [InlineData("---\ndescription: no title\n---\nText\n", "no title")]
    [InlineData("---\ntitle: X\n---\n```ts\nnever closed\n", "never closed")]
    [InlineData("---\ntitle: X\n---\n<Sample file=\"missing.ts\" />\n", "missing")]
    public void A_page_the_converter_cannot_handle_reports_a_problem(string text, string problem)
    {
        var page = Convert(text);
        Assert.Contains(page.Problems, p => p.Contains(problem, StringComparison.Ordinal));
    }

    // covers: AC-8
    [Theory]
    [InlineData("start/mcp.mdx", "start/mcp")]
    [InlineData("realtime/index.mdx", "realtime")]
    [InlineData("index.mdx", "index")]
    public void A_slug_comes_from_the_path(string path, string slug) => Assert.Equal(slug, MdxConverter.SlugOf(path));

    // covers: AC-11
    [Fact]
    public void Sections_carry_github_slugger_anchors_with_repeats_numbered()
    {
        var page = Convert("---\ntitle: X\n---\nIntro.\n\n## Sign in, then `call()`!\n\nA.\n\n### Again\n\nB.\n\n#### Small\n\nC.\n\n## Again\n\nD.\n");
        Assert.Equal([null, "sign-in-then-call", "again", "again-1"], page.Sections.Select(s => s.Anchor));
        Assert.Contains("#### Small", page.Sections[2].Text, StringComparison.Ordinal);
    }

    // covers: AC-12
    [Theory]
    [InlineData("row level security permissions", "database/permissions")]
    [InlineData("upload a large file and resume", "storage/resumable-uploads")]
    [InlineData("sign in with google", "start/google-and-apple-sign-in")]
    [InlineData("magic link", "start/passwordless-sign-in")]
    [InlineData("send an email to topic subscribers", "email/topics")]
    [InlineData("verify webhook signature", "webhooks")]
    [InlineData("run a function on a cron schedule", "functions/triggers")]
    [InlineData("presence", "realtime/presence-broadcast")]
    [InlineData("resize an image thumbnail", "storage/transforms")]
    [InlineData("retry with an idempotency key", "api/idempotency")]
    [InlineData("agent token scopes", "start/agent-tokens")]
    [InlineData("drop a column needs approval", "start/approvals")]
    [InlineData("generate typescript types for tables", "database/typed-queries")]
    [InlineData("store files in s3", "storage/s3")]
    [InlineData("429 rate limit", "api/rate-limits")]
    public void A_golden_query_finds_its_page_in_the_first_three(string query, string slug)
    {
        var hits = Real.Search.Find(query, 3);
        Assert.Contains(slug, hits.Select(h => h.Page.Content.Slug));
    }

    // covers: AC-12
    [Fact]
    public void Most_golden_queries_find_their_page_first_and_an_unrelated_query_finds_nothing()
    {
        (string Query, string Slug)[] golden =
        [
            ("row level security permissions", "database/permissions"), ("upload a large file and resume", "storage/resumable-uploads"),
            ("sign in with google", "start/google-and-apple-sign-in"), ("magic link", "start/passwordless-sign-in"),
            ("send an email to topic subscribers", "email/topics"), ("verify webhook signature", "webhooks"),
            ("run a function on a cron schedule", "functions/triggers"), ("presence", "realtime/presence-broadcast"),
            ("resize an image thumbnail", "storage/transforms"), ("retry with an idempotency key", "api/idempotency"),
            ("agent token scopes", "start/agent-tokens"), ("drop a column needs approval", "start/approvals"),
            ("generate typescript types for tables", "database/typed-queries"), ("store files in s3", "storage/s3"), ("429 rate limit", "api/rate-limits"),
        ];
        var first = golden.Count(g => Real.Search.Find(g.Query, 1).SingleOrDefault()?.Page.Content.Slug == g.Slug);
        Assert.True(first >= 12, $"{first} of 15 golden queries found their page first.");
        Assert.Empty(Real.Search.Find("kubernetes helm", 5));
    }

    // covers: AC-11
    [Fact]
    public void A_hit_carries_its_section_a_bounded_snippet_and_a_rounded_score()
    {
        var hits = Real.Search.Find("resumable upload offset", 5);
        Assert.NotEmpty(hits);
        Assert.All(hits, h =>
        {
            Assert.InRange(h.Snippet.Length, 1, DocsSearch.SnippetLength);
            Assert.Equal(Math.Round(h.Score, 3), h.Score);
            Assert.DoesNotContain("```", h.Snippet, StringComparison.Ordinal);
        });
        Assert.Equal(hits.OrderByDescending(h => h.Score).Select(h => h.Score), hits.Select(h => h.Score));
        Assert.Empty(Real.Search.Find("the and of", 5));
    }

    // covers: AC-11
    [Theory]
    [InlineData("db.row.created events", "db.row.created")]
    [InlineData("sign_in_methods", "sign_in_methods")]
    [InlineData("Uploads", "upload")]
    [InlineData("libraries", "library")]
    [InlineData("429 a x", "429")]
    public void Tokens_keep_names_numbers_and_light_stems(string text, string token) =>
        Assert.Contains(token, DocsSearch.Tokens(text));

    private static string OutsideFences(string markdown)
    {
        var lines = new List<string>();
        var inFence = false;
        foreach (var line in markdown.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            if (!inFence)
            {
                lines.Add(System.Text.RegularExpressions.Regex.Replace(line, "`[^`]*`", ""));
            }
        }

        return string.Join('\n', lines);
    }
}
