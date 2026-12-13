using System.Text;
using System.Text.RegularExpressions;

namespace Orvano.Modules.Ai.Docs;

/// <summary>One page a search found.</summary>
/// <param name="Page">The page.</param>
/// <param name="Section">Its best matching section.</param>
/// <param name="Snippet">At most <see cref="DocsSearch.SnippetLength"/> characters of that section around the first matched term.</param>
/// <param name="Score">The page's score, rounded to three decimals.</param>
internal sealed record DocsHit(DocsPage Page, DocSection Section, string Snippet, double Score);

/// <summary>
/// The docs search (spec 0069, "Search"): BM25 over every page's sections in memory, with weighted fields (page title 3,
/// section heading 2, page description 1.5, section body 1). Built once from the pack; pure and thread safe after that.
/// </summary>
internal sealed partial class DocsSearch
{
    /// <summary>The longest snippet.</summary>
    public const int SnippetLength = 320;

    private const double K1 = 1.2;
    private const double B = 0.75;
    private const double TitleWeight = 3;
    private const double HeadingWeight = 2;
    private const double DescriptionWeight = 1.5;
    private const double BodyWeight = 1;
    private const double SecondSectionWeight = 0.25;
    private const int SnippetLead = 80;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "about", "after", "all", "also", "an", "and", "any", "are", "as", "at", "be", "been", "but", "by", "can", "do", "does",
        "each", "for", "from", "get", "has", "have", "how", "i", "if", "in", "into", "is", "it", "its", "may", "me", "more", "my",
        "no", "not", "of", "on", "one", "only", "or", "other", "our", "so", "some", "than", "that", "the", "their", "them", "then",
        "there", "these", "they", "this", "to", "up", "use", "was", "we", "what", "when", "where", "which", "who", "why", "will",
        "with", "you", "your",
    };

    private readonly List<Entry> _entries = [];
    private readonly Dictionary<string, int> _documentFrequency = new(StringComparer.Ordinal);
    private readonly double _averageLength;

    private sealed record Entry(DocsPage Page, DocSection Section, Dictionary<string, double> Terms, double Length);

    public DocsSearch(IEnumerable<DocsPage> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        foreach (var page in pages)
        {
            var title = Tokens(page.Content.Title);
            var description = Tokens(page.Content.Description);
            foreach (var section in page.Content.Sections)
            {
                var terms = new Dictionary<string, double>(StringComparer.Ordinal);
                Add(terms, title, TitleWeight);
                Add(terms, Tokens(section.Heading ?? ""), HeadingWeight);
                Add(terms, description, DescriptionWeight);
                Add(terms, Tokens(section.Text), BodyWeight);
                _entries.Add(new Entry(page, section, terms, terms.Values.Sum()));
                foreach (var term in terms.Keys)
                {
                    _documentFrequency[term] = _documentFrequency.GetValueOrDefault(term) + 1;
                }
            }
        }

        _averageLength = _entries.Count == 0 ? 1 : _entries.Average(e => e.Length);
    }

    /// <summary>The best <paramref name="limit"/> pages for <paramref name="query"/>, best first; empty when no term matches.</summary>
    public IReadOnlyList<DocsHit> Find(string query, int limit)
    {
        ArgumentNullException.ThrowIfNull(query);
        var terms = Tokens(query).Distinct(StringComparer.Ordinal).Where(_documentFrequency.ContainsKey).ToList();
        if (terms.Count == 0 || limit <= 0)
        {
            return [];
        }

        var count = _entries.Count;
        var idf = terms.ToDictionary(t => t, t => Math.Log(1 + ((count - _documentFrequency[t] + 0.5) / (_documentFrequency[t] + 0.5))), StringComparer.Ordinal);
        var byPage = new Dictionary<string, List<(Entry Entry, double Score)>>(StringComparer.Ordinal);
        foreach (var entry in _entries)
        {
            var score = 0.0;
            foreach (var term in terms)
            {
                if (entry.Terms.TryGetValue(term, out var frequency))
                {
                    score += idf[term] * frequency * (K1 + 1) / (frequency + (K1 * (1 - B + (B * entry.Length / _averageLength))));
                }
            }

            if (score > 0)
            {
                var slug = entry.Page.Content.Slug;
                if (!byPage.TryGetValue(slug, out var list))
                {
                    byPage[slug] = list = [];
                }

                list.Add((entry, score));
            }
        }

        return byPage
            .Select(p =>
            {
                var ranked = p.Value.OrderByDescending(s => s.Score).ToList();
                var total = ranked[0].Score + (ranked.Count > 1 ? SecondSectionWeight * ranked[1].Score : 0);
                return (Best: ranked[0].Entry, Total: total);
            })
            .OrderByDescending(p => p.Total)
            .ThenBy(p => p.Best.Page.Content.Slug, StringComparer.Ordinal)
            .Take(limit)
            .Select(p => new DocsHit(p.Best.Page, p.Best.Section, Snippet(p.Best.Section.Text, terms), Math.Round(p.Total, 3, MidpointRounding.AwayFromZero)))
            .ToList();
    }

    /// <summary>
    /// The search terms of <paramref name="text"/>: lowercase words of letters, digits and <c>_</c> (a word with <c>_</c> also
    /// yields its parts, and a dotted name such as <c>db.row.created</c> is kept whole too), stop words dropped, each stemmed.
    /// </summary>
    public static IReadOnlyList<string> Tokens(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = new List<string>();
        var lower = text.ToLowerInvariant();
        foreach (Match dotted in DottedName().Matches(lower))
        {
            tokens.Add(dotted.Value);
        }

        foreach (Match word in Word().Matches(lower))
        {
            var value = word.Value;
            if (value.Contains('_', StringComparison.Ordinal))
            {
                tokens.Add(value);
                tokens.AddRange(value.Split('_', StringSplitOptions.RemoveEmptyEntries).Where(Counts).Select(Stem));
                continue;
            }

            if (Counts(value))
            {
                tokens.Add(Stem(value));
            }
        }

        return tokens;
    }

    // A word counts when it is longer than one character and not a stop word.
    private static bool Counts(string word) => word.Length > 1 && !StopWords.Contains(word);

    /// <summary>The light stem, one step at most: <c>ies</c> to <c>y</c>, else <c>ing</c> or <c>ed</c> off, else a final <c>s</c> off.</summary>
    public static string Stem(string word)
    {
        ArgumentNullException.ThrowIfNull(word);
        var stem = word;
        if (stem.Length > 4 && stem.EndsWith("ies", StringComparison.Ordinal))
        {
            stem = stem[..^3] + "y";
        }
        else if (stem.Length >= 7 && stem.EndsWith("ing", StringComparison.Ordinal))
        {
            stem = stem[..^3];
        }
        else if (stem.Length >= 6 && stem.EndsWith("ed", StringComparison.Ordinal))
        {
            stem = stem[..^2];
        }
        else if (stem.Length >= 4 && stem.EndsWith('s') && !stem.EndsWith("ss", StringComparison.Ordinal))
        {
            stem = stem[..^1];
        }

        return stem;
    }

    private static void Add(Dictionary<string, double> terms, IReadOnlyList<string> tokens, double weight)
    {
        foreach (var token in tokens)
        {
            terms[token] = terms.GetValueOrDefault(token) + weight;
        }
    }

    /// <summary>A window of the section's plain text that starts a little before the first word matching a query term.</summary>
    internal static string Snippet(string markdown, IReadOnlyCollection<string> terms)
    {
        var text = Plain(markdown);
        if (text.Length <= SnippetLength)
        {
            return text;
        }

        var first = -1;
        foreach (Match word in Word().Matches(text))
        {
            var lower = word.Value.ToLowerInvariant();
            if (terms.Contains(lower) || terms.Contains(Stem(lower)))
            {
                first = word.Index;
                break;
            }
        }

        var start = Math.Max(0, first - SnippetLead);
        if (start > 0)
        {
            var space = text.LastIndexOf(' ', start);
            start = space < 0 ? 0 : space + 1;
        }

        var budget = SnippetLength - (start > 0 ? 1 : 0);
        var end = Math.Min(text.Length, start + budget);
        var cut = end < text.Length;
        if (cut)
        {
            end = Math.Max(start + 1, start + budget - 1);
            var space = text.LastIndexOf(' ', end - 1, end - start);
            if (space > start)
            {
                end = space;
            }
        }

        var snippet = new StringBuilder();
        if (start > 0)
        {
            snippet.Append('…');
        }

        snippet.Append(text.AsSpan(start, end - start).TrimEnd());
        if (cut)
        {
            snippet.Append('…');
        }

        return snippet.ToString();
    }

    // Markdown to one line of plain text: fence markers, heading marks, link targets, emphasis and code ticks removed.
    private static string Plain(string markdown)
    {
        var text = FenceLine().Replace(markdown, " ");
        text = HeadingMark().Replace(text, "");
        text = Link().Replace(text, "${text}");
        text = text.Replace("`", "", StringComparison.Ordinal).Replace("*", "", StringComparison.Ordinal);
        return Spaces().Replace(text, " ").Trim();
    }

    [GeneratedRegex(@"[\p{L}\p{N}_]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"[a-z][a-z0-9_]*(\.[a-z0-9_*]+)+", RegexOptions.CultureInvariant)]
    private static partial Regex DottedName();

    [GeneratedRegex(@"(?m)^\s*(`{3,}|~{3,}).*$", RegexOptions.CultureInvariant)]
    private static partial Regex FenceLine();

    [GeneratedRegex(@"(?m)^#{1,6}\s+", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingMark();

    [GeneratedRegex(@"\[(?<text>[^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
}
