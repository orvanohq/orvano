using Orvano.Wire.Errors;

namespace Orvano.Modules.Email;

/// <summary>The Email module's error codes (spec 0017, "Error codes").</summary>
internal static class EmailErrors
{
    public static readonly ErrorDefinition SmtpNotConfigured = new("email.smtp_not_configured", 409, "SMTP is not set up",
        "No SMTP settings are saved on this instance, so no email can be sent.",
        "An admin saves the SMTP settings in the console, under Instance settings, Email.",
        "/docs/start/email/");

    public static readonly ErrorDefinition SendFailed = new("email.send_failed", 502, "The email could not be sent",
        "The SMTP server refused the email or could not be reached. The detail is the server's own error.",
        "Check the host, port, security and credentials in Instance settings, Email, then send a test again.",
        "/docs/start/email/");

    public static readonly ErrorDefinition TemplateNotFound = new("email.template_not_found", 404, "No such email template",
        "The kind is not one of the four auth emails.",
        "Use verification, magic_link, passcode or password_reset.",
        "/docs/start/email/");

    public static readonly IReadOnlyList<ErrorDefinition> All = [SmtpNotConfigured, SendFailed, TemplateNotFound];
}
