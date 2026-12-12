using Orvano.Contracts;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Templates;

namespace Orvano.Modules.Email.AccountEmails;

/// <summary>
/// The built in account emails (spec 0024, "Templates"; spec 0058 adds the webhook notice): fixed, English, rendered
/// with spec 0017's <see cref="TemplateRenderer"/> and <see cref="ExpiresIn"/> rules in the same plain table layout as
/// the auth emails.
/// </summary>
internal static class AccountTemplates
{
    private const string LinkLabel = "Or open this link:";

    /// <summary>Renders one account email from its values.</summary>
    /// <param name="kind">Which email.</param>
    /// <param name="to">The recipient, shown as <c>{{email}}</c>.</param>
    /// <param name="link">The link.</param>
    /// <param name="organizationName">The organization's name.</param>
    /// <param name="inviterName">Who invited, or <see langword="null"/>.</param>
    /// <param name="role">The invited role's wire name, for an invitation.</param>
    /// <param name="expiresInMinutes">The link's remaining life in whole minutes.</param>
    /// <param name="webhook">What a webhook notice names.</param>
    public static RenderedEmail Render(
        AccountEmailKind kind,
        string to,
        string link,
        string organizationName,
        string? inviterName,
        string? role,
        int expiresInMinutes,
        WebhookNoticePayload? webhook = null)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["email"] = to,
            ["link"] = link,
            ["organization_name"] = organizationName,
            ["expires_in"] = ExpiresIn.Words(expiresInMinutes),
        };
        if (inviterName is not null)
        {
            values["inviter_name"] = inviterName;
        }

        if (role is not null)
        {
            values["role"] = RoleWords(role);
        }

        if (webhook is not null)
        {
            values["project_name"] = webhook.ProjectName;
            values["webhook_url"] = webhook.Url;
            values["failing_since"] = webhook.FailingSince.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
            values["last_error"] = webhook.LastError ?? "unknown";
        }

        var content = For(kind, inviterName is not null);
        return TemplateRenderer.Render(content.Subject, content.Html, content.Text, values);
    }

    /// <summary>The role as the email says it: "an admin", "a developer" or "a viewer".</summary>
    public static string RoleWords(string role) => role switch
    {
        "admin" => "an admin",
        "developer" => "a developer",
        "viewer" => "a viewer",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Not a member role."),
    };

    /// <summary>The template of one kind; an invitation has two subjects, with and without an inviter.</summary>
    public static TemplateContent For(AccountEmailKind kind, bool hasInviter) => kind switch
    {
        AccountEmailKind.Invitation => Build(
            hasInviter ? "{{inviter_name}} invited you to {{organization_name}} on Orvano" : "You're invited to {{organization_name}} on Orvano",
            "Join {{organization_name}} on Orvano",
            hasInviter
                ? "{{inviter_name}} invited {{email}} to join {{organization_name}} on Orvano as {{role}}."
                : "You were invited to join {{organization_name}} on Orvano as {{role}}.",
            "Join {{organization_name}}",
            ["This link works for {{expires_in}}.", "Anyone with this link can join as {{role}}, so don't forward it.", "If you weren't expecting this, you can ignore this email."]),
        AccountEmailKind.PasswordReset => Build(
            "Reset your Orvano password",
            "Reset your password",
            "Someone asked to reset the password of {{email}} on {{organization_name}}'s Orvano.",
            "Reset password",
            ["This link expires in {{expires_in}}.", "If you didn't ask for this, you can ignore this email. Your password is unchanged."]),
        AccountEmailKind.WebhookDisabled => Build(
            "A webhook in {{project_name}} turned itself off",
            "A webhook turned itself off",
            "The webhook {{webhook_url}} in {{project_name}} has failed every delivery since {{failing_since}} (last error: {{last_error}}), so Orvano turned it off.",
            "Open the webhook",
            ["Fix the receiver, turn the webhook back on, then recover the messages it missed from its delivery log.", "You get this email because you are an admin of {{organization_name}}."]),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not an account email kind."),
    };

    private static TemplateContent Build(string subject, string heading, string sentence, string button, IReadOnlyList<string> notes)
    {
        var htmlNotes = string.Join('\n', notes.Select((note, i) =>
            $"""<p style="margin:0{(i == notes.Count - 1 ? "" : " 0 8px")};font-size:14px;line-height:20px;color:#4b5563">{note}</p>"""));
        var html = BuiltInTemplates.Page(heading, $$$"""
            <p style="margin:0 0 24px;font-size:16px;line-height:24px">{{{sentence}}}</p>
            <table role="presentation" cellpadding="0" cellspacing="0" style="margin:0 0 24px"><tr><td style="border-radius:6px;background:#1d4ed8">
            <a href="{{link}}" style="display:inline-block;padding:12px 20px;font-size:16px;font-weight:600;color:#ffffff;text-decoration:none">{{{button}}}</a>
            </td></tr></table>
            <p style="margin:0 0 8px;font-size:14px;line-height:20px;color:#4b5563">{{{LinkLabel}}}</p>
            <p style="margin:0 0 24px;font-size:14px;line-height:20px;word-break:break-all"><a href="{{link}}" style="color:#1d4ed8">{{link}}</a></p>
            {{{htmlNotes}}}
            """);
        var text = $$$"""
            {{{heading}}}

            {{{sentence}}}

            {{{button}}}: {{link}}

            {{{string.Join("\n\n", notes)}}}
            """;
        return new TemplateContent(subject, html, text);
    }
}
