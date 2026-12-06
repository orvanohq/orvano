using System.Net;
using Orvano.Modules.Email.Messages;

namespace Orvano.Modules.Email.Templates;

/// <summary>
/// Renders a template (spec 0017, AC-11): each <c>{{ name }}</c> becomes its value, HTML encoded in the HTML, as is in
/// the text, and in the subject with line breaks turned into spaces. A <c>{{</c> that does not match the pattern, or a
/// name with no value, stays as written.
/// </summary>
internal static class TemplateRenderer
{
    public static RenderedEmail Render(string subject, string html, string text, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var renderedSubject = Replace(subject, values, v => v.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' '));
        return new RenderedEmail(renderedSubject, Replace(text, values, v => v), Replace(html, values, WebUtility.HtmlEncode));
    }

    private static string Replace(string template, IReadOnlyDictionary<string, string> values, Func<string, string> encode) =>
        TemplateRules.Placeholder().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var value) ? encode(value) : m.Value);
}
