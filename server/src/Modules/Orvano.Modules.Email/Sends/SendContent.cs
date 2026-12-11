using Orvano.Modules.Email.AppTemplates;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Templates;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Email.Sends;

/// <summary>
/// The content rules of a send (spec 0054, AC-10 and AC-11, widened by spec 0056, AC-5 to AC-7): sizes, a one line
/// subject, the built in variables (<c>topic_name</c> and <c>unsubscribe_url</c> only in a topic send) and custom
/// variables, whose values come from the send's <c>variables</c>.
/// </summary>
internal static class SendContent
{
    /// <summary>Checks inline content and the reply to address; adds one error per bad field.</summary>
    public static void Check(string? subject, string? text, string? html, string? replyTo, bool topic, List<FieldError> errors, out string? checkedReplyTo)
    {
        ArgumentNullException.ThrowIfNull(errors);
        AppTemplateRules.CheckContent(subject, text, html, topicAllowed: topic, errors);
        CheckReplyTo(replyTo, errors, out checkedReplyTo);
    }

    public static void CheckReplyTo(string? replyTo, List<FieldError> errors, out string? checkedReplyTo)
    {
        ArgumentNullException.ThrowIfNull(errors);
        checkedReplyTo = null;
        if (replyTo is not null)
        {
            if (EmailAddressRule.TryCheck(replyTo, out var address, out var reason))
            {
                checkedReplyTo = address;
            }
            else
            {
                errors.Add(new FieldError("body", "reply_to", "invalid_format", reason));
            }
        }
    }

    /// <summary>The text footer of a topic send (AC-18), added when the text lacks <c>{{unsubscribe_url}}</c>.</summary>
    public const string TextFooter = "\n\n--\nYou get this email because you subscribed to {{topic_name}}.\nUnsubscribe: {{unsubscribe_url}}\n";

    /// <summary>The HTML footer of a topic send (AC-18).</summary>
    public const string HtmlFooter =
        "<p style=\"margin:24px 0 0;font-size:12px;line-height:18px;color:#6b7280\">You get this email because you subscribed to {{topic_name}}. "
        + "<a href=\"{{unsubscribe_url}}\" style=\"color:#6b7280\">Unsubscribe</a></p>";

    /// <summary>
    /// Renders the send for one recipient in one pass (spec 0056, AC-8). A topic send gets the footer in each part that
    /// does not already hold <c>{{unsubscribe_url}}</c>; in HTML it goes before the last <c>&lt;/body&gt;</c>, else at the
    /// end. A send without HTML renders an empty HTML part, which the builder leaves out. The built in values win over
    /// the send's own, which never hold a built in name.
    /// </summary>
    public static RenderedEmail Render(bool topicSend, SendContentRecord content, IReadOnlyDictionary<string, string> builtIns)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(builtIns);
        var text = content.Text;
        var html = content.Html ?? "";
        if (topicSend)
        {
            if (!HasUnsubscribe(text))
            {
                text += TextFooter;
            }

            if (content.Html is not null && !HasUnsubscribe(html))
            {
                var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                html = end >= 0 ? html.Insert(end, HtmlFooter) : html + HtmlFooter;
            }
        }

        var values = new Dictionary<string, string>(content.Variables, StringComparer.Ordinal);
        foreach (var (name, value) in builtIns)
        {
            values[name] = value;
        }

        return TemplateRenderer.Render(content.Subject, html, text, values);
    }

    private static bool HasUnsubscribe(string part) =>
        TemplateRules.Placeholder().Matches(part).Any(m => m.Groups[1].Value == "unsubscribe_url");
}

/// <summary>The sender name of a project's email (spec 0054, "Value sourcing").</summary>
internal static class SendNames
{
    /// <summary>The project's own settings' <c>from_name</c> when it has one, else the project's name.</summary>
    public static string FromName(EffectiveSettings settings, string projectName)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Project is not null && settings.Settings.FromName is { } name ? name : projectName;
    }
}
