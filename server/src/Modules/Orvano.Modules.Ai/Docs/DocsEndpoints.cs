using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;

namespace Orvano.Modules.Ai.Docs;

/// <summary>One docs page in short.</summary>
/// <param name="Slug">The page's slug, such as <c>start/mcp</c>; <c>index</c> is the docs home.</param>
/// <param name="Title">The page title.</param>
/// <param name="Description">The page's one line description, or empty.</param>
/// <param name="Uri">The page's MCP resource URI, <c>orvano://docs/&lt;slug&gt;</c>.</param>
/// <param name="Url">The page's address on the docs site.</param>
internal sealed record DocPageSummary(string Slug, string Title, string Description, string Uri, string Url);

/// <summary>Every docs page built into this server, by slug.</summary>
/// <param name="Data">The pages, in slug order.</param>
internal sealed record DocPageList(IReadOnlyList<DocPageSummary> Data);

/// <summary>One docs page as Markdown.</summary>
/// <param name="Slug">The page's slug.</param>
/// <param name="Title">The page title.</param>
/// <param name="Description">The page's one line description, or empty.</param>
/// <param name="Uri">The page's MCP resource URI.</param>
/// <param name="Url">The page's address on the docs site.</param>
/// <param name="Markdown">The whole page as Markdown, opening with its title. Links to other pages are <c>orvano://docs/&lt;slug&gt;</c>.</param>
internal sealed record DocPage(string Slug, string Title, string Description, string Uri, string Url, string Markdown);

/// <summary>The part of a page a search hit points at.</summary>
/// <param name="Heading">The section's heading, or null for the part of the page before its first heading.</param>
/// <param name="Anchor">The heading's anchor on the docs site, or null.</param>
internal sealed record DocSearchSection(string? Heading, string? Anchor);

/// <summary>One page a docs search found.</summary>
/// <param name="Slug">The page's slug.</param>
/// <param name="Title">The page title.</param>
/// <param name="Description">The page's one line description, or empty.</param>
/// <param name="Uri">The page's MCP resource URI.</param>
/// <param name="Url">The page's address on the docs site.</param>
/// <param name="Section">The page's best matching section.</param>
/// <param name="Snippet">At most 320 characters of that section's plain text around the first matched word.</param>
/// <param name="Score">How well the page matched, higher is better, rounded to three decimals.</param>
internal sealed record DocSearchHit(string Slug, string Title, string Description, string Uri, string Url, DocSearchSection Section, string Snippet, double Score);

/// <summary>The answer of a docs search.</summary>
/// <param name="Query">The query as sent, trimmed.</param>
/// <param name="Results">The pages found, best first; empty when no word matched.</param>
internal sealed record DocSearchResult(string Query, IReadOnlyList<DocSearchHit> Results);

/// <summary>
/// The docs operations (spec 0069, AC-9 to AC-11): <c>doc.list</c>, <c>doc.get</c> (the MCP tool <c>get_doc</c>) and
/// <c>doc.search</c> (the MCP tool <c>search_docs</c>), over the docs built into this server. They read nothing else and
/// write nothing.
/// </summary>
internal static class DocsEndpoints
{
    /// <summary>The slug grammar: lowercase words joined by <c>-</c>, in parts joined by <c>/</c>.</summary>
    public const string SlugPattern = "^[a-z0-9][a-z0-9-]*(/[a-z0-9][a-z0-9-]*)*$";

    /// <summary>The longest slug.</summary>
    public const int MaxSlugLength = 100;

    /// <summary>The longest query.</summary>
    public const int MaxQueryLength = 200;

    /// <summary>The most results a search answers.</summary>
    public const int MaxLimit = 10;

    /// <summary>The results a search answers without <c>limit</c>.</summary>
    public const int DefaultLimit = 5;

    private const string SearchTool = """
        Search the Orvano docs for how to do something: SDK calls, sign in, tables and permission rules, storage, realtime, functions, webhooks, email, errors and limits. Pass q, a few words such as "upload a large file" or an error code. Answers up to limit pages (default 5), best first, each with the best matching section, a snippet and a slug; read a whole page with get_doc. The docs match this server's version.
        """;

    private const string GetTool = """
        Read one page of the Orvano docs as Markdown, by its slug, such as start/mcp or database/permissions. Get slugs from search_docs. Links to other pages are written orvano://docs/<slug>; read them with get_doc and that slug.
        """;

    public static void Map(RouteGroupBuilder docs)
    {
        docs.MapGet("", List)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents()
            .WithName("doc.list")
            .WithSummary("List the docs pages built into this server, with their slugs, titles and resource URIs.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        docs.MapGet("/page", Get)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents()
            .WithName("doc.get")
            .WithSummary("Read one docs page as Markdown, by its slug.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AiErrors.DocsPageNotFound)
            .McpTool("get_doc", "Read a docs page", GetTool);

        docs.MapGet("/search", Search)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents()
            .WithName("doc.search")
            .WithSummary("Search the docs built into this server: the best pages for a few words, each with its best section and a snippet.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("search_docs", "Search the Orvano docs", SearchTool);
    }

    private static Ok<DocPageList> List(DocsPack pack) =>
        TypedResults.Ok(new DocPageList([.. pack.Pages.Select(Summary)]));

    private static Results<Ok<DocPage>, ProblemResult> Get(
        [Description("The page's slug, such as start/mcp or database/permissions.")]
        [FromQuery(Name = "slug"), Required, StringLength(MaxSlugLength, MinimumLength = 1), RegularExpression(SlugPattern)] string? slug,
        DocsPack pack)
    {
        var page = pack.Find(slug!);
        if (page is null)
        {
            return AiErrors.DocsPageNotFound.Problem($"No docs page has the slug {slug}.");
        }

        var content = page.Content;
        return TypedResults.Ok(new DocPage(content.Slug, content.Title, content.Description, page.Uri, page.Url, content.Markdown));
    }

    private static Ok<DocSearchResult> Search(
        [Description("A few words to search for, such as \"upload a large file\" or an error code: 1 to 200 characters.")]
        [FromQuery(Name = "q"), Required, StringLength(MaxQueryLength, MinimumLength = 1)] string? q,
        [Description("The most pages to answer: 1 to 10, default 5.")]
        [FromQuery(Name = "limit"), Range(1, MaxLimit)] int? limit,
        DocsPack pack)
    {
        var query = q!.Trim();
        var hits = pack.Search.Find(query, limit ?? DefaultLimit);
        return TypedResults.Ok(new DocSearchResult(query, [.. hits.Select(h =>
        {
            var s = Summary(h.Page);
            return new DocSearchHit(s.Slug, s.Title, s.Description, s.Uri, s.Url, new DocSearchSection(h.Section.Heading, h.Section.Anchor), h.Snippet, h.Score);
        })]));
    }

    private static DocPageSummary Summary(DocsPage page) =>
        new(page.Content.Slug, page.Content.Title, page.Content.Description, page.Uri, page.Url);
}
