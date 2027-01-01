namespace Orvano.Modules.Database.Sql;

/// <summary>
/// The SQL console's text checks (spec 0039, AC-9). They give clear messages and keep Npgsql's statement splitter from
/// ever seeing a second statement; they are not the wall (the login, the read only transaction and the cursor are).
/// </summary>
internal static class SqlQueryText
{
    /// <summary>The keywords a query may start with.</summary>
    public static readonly IReadOnlySet<string> QueryKeywords = new HashSet<string>(StringComparer.Ordinal) { "SELECT", "WITH", "VALUES", "TABLE" };

    private const int MaxKeywordLength = 30;

    /// <summary>
    /// Checks <paramref name="sql"/>: trailing white space, comments and semicolons are removed and must leave
    /// something; no <c>;</c> may be left anywhere; the first keyword must be a query's. Answers the text to send, or
    /// the refusal's detail.
    /// </summary>
    public static (string? Text, string? Refusal) Check(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var text = TrimEnd(sql);
        if (text.Length == 0)
        {
            return (null, "The text holds no query.");
        }

        if (text.Contains(';', StringComparison.Ordinal))
        {
            return (null, "Only one statement can run here.");
        }

        var keyword = FirstKeyword(text);
        if (keyword is null)
        {
            return (null, "The text holds no query.");
        }

        return QueryKeywords.Contains(keyword) ? (text, null) : (null, $"{keyword} is not a query.");
    }

    /// <summary>
    /// Removes, from the end, white space, semicolons and comments. A small lexer walks the text so that comment marks
    /// inside strings (<c>'a--b'</c>), quoted names and dollar quoted strings are not taken for comments: the text kept
    /// ends at the last character of the last token that is not white space, a comment or a semicolon.
    /// </summary>
    public static string TrimEnd(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var end = 0;
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c) || c == ';')
            {
                i++;
            }
            else if (c == '-' && At(sql, i + 1, '-'))
            {
                i = SkipLineComment(sql, i);
            }
            else if (c == '/' && At(sql, i + 1, '*'))
            {
                i = SkipBlockComment(sql, i);
            }
            else if (c == '\'')
            {
                var escapes = i > 0 && (sql[i - 1] is 'E' or 'e') && (i < 2 || !IsWordChar(sql[i - 2]));
                i = SkipQuoted(sql, i, '\'', escapes);
                end = i;
            }
            else if (c == '"')
            {
                i = SkipQuoted(sql, i, '"', backslashEscapes: false);
                end = i;
            }
            else if (c == '$' && DollarTag(sql, i) is { } tag)
            {
                var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + tag.Length;
                end = i;
            }
            else
            {
                i++;
                end = i;
            }
        }

        return sql[..end];
    }

    private static bool At(string text, int index, char c) => index < text.Length && text[index] == c;

    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '$';

    // A string or quoted name from its opening quote; a doubled quote stays inside. Answers the index after it, or the
    // end for an unclosed one.
    private static int SkipQuoted(string text, int start, char quote, bool backslashEscapes)
    {
        var i = start + 1;
        while (i < text.Length)
        {
            if (backslashEscapes && text[i] == '\\')
            {
                i += 2;
            }
            else if (text[i] == quote)
            {
                if (At(text, i + 1, quote))
                {
                    i += 2;
                }
                else
                {
                    return i + 1;
                }
            }
            else
            {
                i++;
            }
        }

        return text.Length;
    }

    // "$$" or "$tag$" where the tag is a letter or underscore and then letters, digits and underscores; "$1" is a
    // parameter, not a quote. A "$" inside a word (an identifier such as a$b) opens nothing.
    private static string? DollarTag(string text, int start)
    {
        if (start > 0 && IsWordChar(text[start - 1]))
        {
            return null;
        }

        var i = start + 1;
        if (i < text.Length && (char.IsAsciiDigit(text[i])))
        {
            return null;
        }

        while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'))
        {
            i++;
        }

        return i < text.Length && text[i] == '$' ? text[start..(i + 1)] : null;
    }

    /// <summary>
    /// The first run of ASCII letters after white space, comments and opening parentheses, upper cased and cut at 30
    /// characters; <see langword="null"/> when there is none.
    /// </summary>
    public static string? FirstKeyword(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c) || c == '(')
            {
                i++;
            }
            else if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                i = SkipLineComment(text, i);
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i = SkipBlockComment(text, i);
            }
            else
            {
                break;
            }
        }

        var start = i;
        while (i < text.Length && char.IsAsciiLetter(text[i]))
        {
            i++;
        }

        if (i == start)
        {
            return null;
        }

        var word = text[start..Math.Min(i, start + MaxKeywordLength)];
        return word.ToUpperInvariant();
    }

    // A line feed or a carriage return ends a "--" comment, as in Postgres. Answers the index after it, or the end.
    private static int SkipLineComment(string text, int start)
    {
        var newline = text.AsSpan(start).IndexOfAny('\n', '\r');
        return newline < 0 ? text.Length : start + newline + 1;
    }

    // Postgres block comments nest. Answers the index after the comment, or the end for an unclosed one.
    private static int SkipBlockComment(string text, int start)
    {
        var depth = 0;
        var i = start;
        while (i < text.Length)
        {
            if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                depth++;
                i += 2;
            }
            else if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '/')
            {
                depth--;
                i += 2;
                if (depth == 0)
                {
                    return i;
                }
            }
            else
            {
                i++;
            }
        }

        return text.Length;
    }
}
