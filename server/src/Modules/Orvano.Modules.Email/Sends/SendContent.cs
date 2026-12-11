using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Templates;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Email.Sends;

/// <summary>
/// The content rules of a send (spec 0054, AC-10 and AC-11): sizes, a one line subject, and only the send's variables:
/// <c>app_name</c> and <c>email</c> always, <c>topic_name</c> and <c>unsubscribe_url</c> in a topic send.
/// </summary>
internal static class SendContent
{
    public const int MaxSubject = 200;
    public const int MaxText = 50_000;
    public const int MaxHtml = 100_000;

    private static readonly string[] UserVariables = ["app_name", "email"];
    private static readonly string[] TopicVariables = ["app_name", "email", "topic_name", "unsubscribe_url"];

    /// <summary>Checks the four content fields; adds one error per bad field.</summary>
    public static void Check(string? subject, string? text, string? html, string? replyTo, bool topic, List<FieldError> errors, out string? checkedReplyTo)
    {
        ArgumentNullException.ThrowIfNull(errors);
        checkedReplyTo = null;
        var names = topic ? TopicVariables : UserVariables;
        if (subject is null || subject.Length is < 1 or > MaxSubject)
        {
            errors.Add(new FieldError("body", "subject", "invalid_length", $"The subject must be 1 to {MaxSubject} characters."));
        }
        else if (subject.Contains('\r', StringComparison.Ordinal) || subject.Contains('\n', StringComparison.Ordinal))
        {
            errors.Add(new FieldError("body", "subject", "invalid_format", "The subject must be one line, with no line break."));
        }
        else
        {
            CheckVariables("subject", subject, names, topic, errors);
        }

        if (text is null || text.Length is < 1 or > MaxText)
        {
            errors.Add(new FieldError("body", "text", "invalid_length", $"The text must be 1 to {MaxText:N0} characters."));
        }
        else
        {
            CheckVariables("text", text, names, topic, errors);
        }

        if (html is not null)
        {
            if (html.Length is < 1 or > MaxHtml)
            {
                errors.Add(new FieldError("body", "html", "invalid_length", $"The HTML must be 1 to {MaxHtml:N0} characters, or left out."));
            }
            else
            {
                CheckVariables("html", html, names, topic, errors);
            }
        }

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

    private static void CheckVariables(string field, string value, string[] names, bool topic, List<FieldError> errors)
    {
        var unknown = TemplateRules.Placeholder().Matches(value).Select(m => m.Groups[1].Value).FirstOrDefault(n => !names.Contains(n));
        if (unknown is null)
        {
            return;
        }

        var hint = !topic && TopicVariables.Contains(unknown)
            ? $"{{{{{unknown}}}}} works only in a topic send."
            : $"{{{{{unknown}}}}} is not a variable of a send. Use {string.Join(", ", names.Select(n => $"{{{{{n}}}}}"))}.";
        errors.Add(new FieldError("body", field, "unknown_variable", hint));
    }

    /// <summary>The text footer of a topic send (AC-18), added when the text lacks <c>{{unsubscribe_url}}</c>.</summary>
    public const string TextFooter = "\n\n--\nYou get this email because you subscribed to {{topic_name}}.\nUnsubscribe: {{unsubscribe_url}}\n";

    /// <summary>The HTML footer of a topic send (AC-18).</summary>
    public const string HtmlFooter =
        "<p style=\"margin:24px 0 0;font-size:12px;line-height:18px;color:#6b7280\">You get this email because you subscribed to {{topic_name}}. "
        + "<a href=\"{{unsubscribe_url}}\" style=\"color:#6b7280\">Unsubscribe</a></p>";

    /// <summary>
    /// Renders the send for one recipient. A topic send gets the footer in each part that does not already hold
    /// <c>{{unsubscribe_url}}</c>; in HTML it goes before the last <c>&lt;/body&gt;</c>, else at the end. A send without
    /// HTML renders an empty HTML part, which the builder leaves out.
    /// </summary>
    public static RenderedEmail Render(SendRecord send, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(send);
        var text = send.Text;
        var html = send.Html ?? "";
        if (send.IsTopicSend)
        {
            if (!HasUnsubscribe(text))
            {
                text += TextFooter;
            }

            if (send.Html is not null && !HasUnsubscribe(html))
            {
                var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                html = end >= 0 ? html.Insert(end, HtmlFooter) : html + HtmlFooter;
            }
        }

        return TemplateRenderer.Render(send.Subject, html, text, values);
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
