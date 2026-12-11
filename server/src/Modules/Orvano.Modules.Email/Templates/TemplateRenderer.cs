using System.Net;
using Orvano.Modules.Email.Messages;

namespace Orvano.Modules.Email.Templates;

/// <summary>
/// Renders a template (spec 0017, AC-11): each <c>{{ name }}</c> becomes its value, HTML encoded in the HTML, as is in
/// the text, and in the subject with every control character and line separator turned into a space (spec 0056). A <c>{{</c> that does not match the pattern, or a
/// name with no value, stays as written.
/// </summary>
internal static class TemplateRenderer
{
    public static RenderedEmail Render(string subject, string html, string text, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var renderedSubject = Replace(subject, values, OneLine);
        return new RenderedEmail(renderedSubject, Replace(text, values, v => v), Replace(html, values, WebUtility.HtmlEncode));
    }

    /// <summary>
    /// A value as it may stand in a subject (spec 0056, AC-8): a CR LF pair, then every other control character and the
    /// Unicode line and paragraph separators (U+0085, U+2028, U+2029), become one space each.
    /// </summary>
    public static string OneLine(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var pairs = value.Replace("\r\n", " ", StringComparison.Ordinal);
        return string.Create(pairs.Length, pairs, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c;
            }
        });
    }

    private static string Replace(string template, IReadOnlyDictionary<string, string> values, Func<string, string> encode) =>
        TemplateRules.Placeholder().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var value) ? encode(value) : m.Value);
}
