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
        "The project has no app email template with this key, or the kind is not one of the four auth emails.",
        "List the project's templates, or for an auth email use verification, magic_link, passcode or password_reset.",
        "/docs/email/templates/");

    private const string TemplateDocs = "/docs/email/templates/";
    private const string SchedulingDocs = "/docs/email/scheduling/";

    public static readonly ErrorDefinition TemplateExists = new("email.template_exists", 409, "That template key is taken",
        "The project already has an email template with this key.",
        "Pick another key, or update the existing template.",
        TemplateDocs);

    public static readonly ErrorDefinition TemplateLimitReached = new("email.template_limit_reached", 409, "Too many templates",
        "The project has as many email templates as the instance allows.",
        "Delete a template you no longer use, or ask your admin to raise Email:Templates:MaxPerProject.",
        TemplateDocs);

    public static readonly ErrorDefinition SendNotCancelable = new("email.send_not_cancelable", 409, "The send already went out",
        "The send has started (its emails are being made or sent) or has ended, so it can no longer be canceled.",
        "Only a send that has not started can be canceled.",
        SchedulingDocs);

    private const string SendingDocs = "/docs/email/sending/";
    private const string TopicDocs = "/docs/email/topics/";

    public static readonly ErrorDefinition TopicNotFound = new("email.topic_not_found", 404, "No such email topic",
        "The project has no topic with this key, or it is not one you may join.",
        "List the project's topics, or create this one.",
        TopicDocs);

    public static readonly ErrorDefinition TopicExists = new("email.topic_exists", 409, "That topic key is taken",
        "The project already has a topic with this key.",
        "Pick another key, or update the existing topic.",
        TopicDocs);

    public static readonly ErrorDefinition TopicLimitReached = new("email.topic_limit_reached", 409, "Too many topics",
        "The project has as many topics as the instance allows.",
        "Delete a topic you no longer use, or ask your admin to raise Email:Topics:MaxPerProject.",
        TopicDocs);

    public static readonly ErrorDefinition SubscriberOptedOut = new("email.subscriber_opted_out", 409, "The user opted out of this topic",
        "The user left this topic themselves, so only they can join it again.",
        "Only the user can subscribe again, from your app.",
        TopicDocs);

    public static readonly ErrorDefinition RecipientNotFound = new("email.recipient_not_found", 422, "Not a user of this project",
        "One or more user IDs are not users of this project.",
        "Send only to IDs from this project's users.",
        SendingDocs);

    public static readonly ErrorDefinition SendNotFound = new("email.send_not_found", 404, "No such send",
        "The project has no send with this ID. Old sends are trimmed.",
        "Sends are kept for Email:Messages:Retention; list the recent sends.",
        SendingDocs);

    public static readonly ErrorDefinition SendLimitReached = new("email.send_limit_reached", 429, "Daily sending limit reached",
        "This send would take the project past its daily recipient limit.",
        "Wait until the time in the detail, or ask your admin to raise Email:Sending:DailyRecipientLimit.",
        SendingDocs);

    public static readonly ErrorDefinition UnsubscribeLinkInvalid = new("email.unsubscribe_link_invalid", 404, "This unsubscribe link does not work",
        "The link is damaged, or its topic or account is gone.",
        "The topic or the account may be gone; you get no more email from it.",
        TopicDocs);

    public static readonly IReadOnlyList<ErrorDefinition> All =
    [
        SmtpNotConfigured, SendFailed, TemplateNotFound, TopicNotFound, TopicExists, TopicLimitReached, SubscriberOptedOut,
        RecipientNotFound, SendNotFound, SendLimitReached, UnsubscribeLinkInvalid, TemplateExists, TemplateLimitReached, SendNotCancelable,
    ];
}
