using System.Reflection;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;

namespace Orvano.Modules.Ai.Docs;

/// <summary>The files a docs pack is built from, keyed by their path under each root, with <c>/</c> separators.</summary>
/// <param name="Pages">Every <c>.mdx</c> page, by its path under <c>website/src/content/docs/docs/</c>.</param>
/// <param name="Samples">Every sample, by its path under <c>website/samples/</c>.</param>
/// <param name="Starters">Every starter template file, by its path under <c>runtimes/</c>.</param>
internal sealed record DocsFiles(
    IReadOnlyDictionary<string, string> Pages,
    IReadOnlyDictionary<string, string> Samples,
    IReadOnlyDictionary<string, string> Starters)
{
    /// <summary>The logical name prefix of each embedded group (set in the module's project file).</summary>
    public const string PagesPrefix = "docs/pages/";

    /// <inheritdoc cref="PagesPrefix"/>
    public const string SamplesPrefix = "docs/samples/";

    /// <inheritdoc cref="PagesPrefix"/>
    public const string StartersPrefix = "docs/runtimes/";

    /// <summary>The files the build embedded into <paramref name="assembly"/> (spec 0069, AC-8).</summary>
    public static DocsFiles Embedded(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var pages = new Dictionary<string, string>(StringComparer.Ordinal);
        var samples = new Dictionary<string, string>(StringComparer.Ordinal);
        var starters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var key = name.Replace('\\', '/');
            var target = key.StartsWith(PagesPrefix, StringComparison.Ordinal) ? (pages, PagesPrefix)
                : key.StartsWith(SamplesPrefix, StringComparison.Ordinal) ? (samples, SamplesPrefix)
                : key.StartsWith(StartersPrefix, StringComparison.Ordinal) ? (starters, StartersPrefix)
                : default;
            if (target.Item1 is null)
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"The embedded file {name} cannot be read.");
            using var reader = new StreamReader(stream);
            target.Item1[key[target.Item2.Length..]] = reader.ReadToEnd();
        }

        return new DocsFiles(pages, samples, starters);
    }
}

/// <summary>A page as the docs operations answer it.</summary>
/// <param name="Content">The converted page.</param>
/// <param name="Uri">Its resource URI, <c>orvano://docs/&lt;slug&gt;</c>.</param>
/// <param name="Url">Its address on the docs site.</param>
internal sealed record DocsPage(DocPageContent Content, string Uri, string Url);

/// <summary>
/// The docs built into this server (spec 0069): every page converted once, on first use, and the search index over them.
/// Immutable after it is built.
/// </summary>
internal sealed class DocsPack
{
    private readonly Lazy<(IReadOnlyList<DocsPage> Pages, IReadOnlyDictionary<string, DocsPage> BySlug, DocsSearch Search)> _built;

    public DocsPack(IOptions<ApiOptions> api)
        : this(() => DocsFiles.Embedded(typeof(DocsPack).Assembly), api?.Value.DocsBaseUrl ?? throw new ArgumentNullException(nameof(api)))
    {
    }

    /// <summary>A pack over <paramref name="files"/>, for tests.</summary>
    public DocsPack(Func<DocsFiles> files, string docsBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(docsBaseUrl);
        _built = new Lazy<(IReadOnlyList<DocsPage>, IReadOnlyDictionary<string, DocsPage>, DocsSearch)>(() => Build(files(), docsBaseUrl),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Every page, in slug order.</summary>
    public IReadOnlyList<DocsPage> Pages => _built.Value.Pages;

    /// <summary>The search index.</summary>
    public DocsSearch Search => _built.Value.Search;

    /// <summary>The page with <paramref name="slug"/>, or null.</summary>
    public DocsPage? Find(string slug) => _built.Value.BySlug.GetValueOrDefault(slug);

    /// <summary>The docs site address of the page with <paramref name="slug"/>: the base, <c>/docs/</c>, the slug and <c>/</c>.</summary>
    public static string UrlOf(string docsBaseUrl, string slug) =>
        slug == "index" ? $"{docsBaseUrl}/docs/" : $"{docsBaseUrl}/docs/{slug}/";

    private static (IReadOnlyList<DocsPage>, IReadOnlyDictionary<string, DocsPage>, DocsSearch) Build(DocsFiles files, string docsBaseUrl)
    {
        // The site also has pages the pack leaves out: the generated .md lists (spec 0099). A link to one goes to the site.
        var slugs = files.Pages.Keys.Select(MdxConverter.SlugOf).ToHashSet(StringComparer.Ordinal);
        var pages = files.Pages
            .Select(p => MdxConverter.Convert(p.Key, p.Value, files.Samples.GetValueOrDefault, files.Starters.GetValueOrDefault,
                slug => slugs.Contains(slug) ? null : UrlOf(docsBaseUrl, slug)))
            .Select(c => new DocsPage(c, MdxConverter.UriPrefix + c.Slug, UrlOf(docsBaseUrl, c.Slug)))
            .OrderBy(p => p.Content.Slug, StringComparer.Ordinal)
            .ToList();

        // A repeated slug keeps its first page; the pack test fails on it.
        var bySlug = new Dictionary<string, DocsPage>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            bySlug.TryAdd(page.Content.Slug, page);
        }

        return (pages, bySlug, new DocsSearch(pages));
    }
}
