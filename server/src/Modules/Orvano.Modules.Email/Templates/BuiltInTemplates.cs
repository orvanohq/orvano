using Orvano.Contracts;

namespace Orvano.Modules.Email.Templates;

/// <summary>One template's three fields.</summary>
internal sealed record TemplateContent(string Subject, string Html, string Text);

/// <summary>
/// The four default auth emails (spec 0017, "Built in defaults"): English, short and plain. The HTML is one table with
/// inline styles only, no images and no outside CSS or fonts, and reads fine without HTML; the text says the same.
/// </summary>
internal static class BuiltInTemplates
{
    public static TemplateContent For(AuthEmailKind kind) => kind switch
    {
        AuthEmailKind.Verification => Link(
            "Confirm your email for {{app_name}}",
            "Confirm your email",
            "Confirm that {{email}} is your email address to finish signing up for {{app_name}}.",
            "Confirm email",
            "If you didn't sign up, you can ignore this email."),
        AuthEmailKind.MagicLink => Link(
            "Your sign in link for {{app_name}}",
            "Sign in to {{app_name}}",
            "Use the button below to sign in to {{app_name}} as {{email}}.",
            "Sign in",
            "If you didn't ask to sign in, you can ignore this email."),
        AuthEmailKind.PasswordReset => Link(
            "Reset your {{app_name}} password",
            "Reset your password",
            "Someone asked to reset the {{app_name}} password for {{email}}. Use the button below to choose a new one.",
            "Reset password",
            "If you didn't ask for this, your password is unchanged."),
        AuthEmailKind.Passcode => Passcode(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not an auth email kind."),
    };

    private static TemplateContent Link(string subject, string heading, string sentence, string button, string ignore)
    {
        var html = Page(heading, $$$"""
            <p style="margin:0 0 24px;font-size:16px;line-height:24px">{{{sentence}}}</p>
            <table role="presentation" cellpadding="0" cellspacing="0" style="margin:0 0 24px"><tr><td style="border-radius:6px;background:#1d4ed8">
            <a href="{{link}}" style="display:inline-block;padding:12px 20px;font-size:16px;font-weight:600;color:#ffffff;text-decoration:none">{{{button}}}</a>
            </td></tr></table>
            <p style="margin:0 0 8px;font-size:14px;line-height:20px;color:#4b5563">Or open this link:</p>
            <p style="margin:0 0 24px;font-size:14px;line-height:20px;word-break:break-all"><a href="{{link}}" style="color:#1d4ed8">{{link}}</a></p>
            <p style="margin:0 0 8px;font-size:14px;line-height:20px;color:#4b5563">This link expires in {{expires_in}}.</p>
            <p style="margin:0;font-size:14px;line-height:20px;color:#4b5563">{{{ignore}}}</p>
            """);
        var text = $$$"""
            {{{heading}}}

            {{{sentence}}}

            {{{button}}}: {{link}}

            This link expires in {{expires_in}}.

            {{{ignore}}}
            """;
        return new TemplateContent(subject, html, text);
    }

    private static TemplateContent Passcode()
    {
        const string Ignore = "If you didn't ask for this code, you can ignore this email.";
        var html = Page("Your sign in code", $$$"""
            <p style="margin:0 0 16px;font-size:16px;line-height:24px">Enter this code in {{app_name}} to sign in as {{email}}:</p>
            <p style="margin:0 0 24px;font-family:Menlo,Consolas,monospace;font-size:32px;line-height:40px;font-weight:700;letter-spacing:6px">{{code}}</p>
            <p style="margin:0 0 8px;font-size:14px;line-height:20px;color:#4b5563">This code expires in {{expires_in}}.</p>
            <p style="margin:0;font-size:14px;line-height:20px;color:#4b5563">{{{Ignore}}}</p>
            """);
        var text = $$$"""
            Your sign in code

            Enter this code in {{app_name}} to sign in as {{email}}:

            {{code}}

            This code expires in {{expires_in}}.

            {{{Ignore}}}
            """;
        return new TemplateContent("Your {{app_name}} code: {{code}}", html, text);
    }

    internal static string Page(string heading, string body) => $$$"""
        <!DOCTYPE html>
        <html lang="en">
        <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{{heading}}}</title></head>
        <body style="margin:0;padding:0;background:#f3f4f6">
        <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f3f4f6"><tr><td align="center" style="padding:32px 16px">
        <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:560px;background:#ffffff;border-radius:8px"><tr><td style="padding:32px;font-family:-apple-system,Segoe UI,Helvetica,Arial,sans-serif;color:#111827">
        <h1 style="margin:0 0 16px;font-size:22px;line-height:28px">{{{heading}}}</h1>
        {{{body}}}
        </td></tr></table>
        </td></tr></table>
        </body>
        </html>
        """;
}
