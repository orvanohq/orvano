using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The SMTP settings and auth template events of spec 0017 ("Events"). None holds a password, a link or a code.

/// <summary>The payload of the <c>smtp_settings.updated</c> event.</summary>
/// <param name="Host">The SMTP server's host name or IP address.</param>
/// <param name="Port">Its port.</param>
/// <param name="Security"><c>none</c>, <c>starttls</c> or <c>tls</c>.</param>
/// <param name="FromAddress">The address every email is sent from.</param>
/// <param name="HasPassword">Whether a password is saved. The password itself never leaves the server.</param>
/// <param name="Changed">The names of the fields this save sent.</param>
public sealed record SmtpSettingsUpdated(string Host, int Port, string Security, string FromAddress, bool HasPassword, IReadOnlyList<string> Changed)
{
    /// <summary>The event type and audit action: <c>smtp_settings.updated</c>.</summary>
    public const string Type = "smtp_settings.updated";

    /// <summary>The event's definition, registered by the Email module.</summary>
    public static EventDefinition<SmtpSettingsUpdated> Definition { get; } = new(
        Type,
        "The SMTP settings were saved",
        "Sent when an admin saves the instance's SMTP settings, the first time or as a change. The password is never in the payload; has_password says whether one is saved.",
        OrvanoJsonContext.Default.SmtpSettingsUpdated);
}

/// <summary>The payload of the <c>smtp_settings.deleted</c> event.</summary>
/// <param name="Host">The SMTP server the settings pointed at.</param>
/// <param name="FromAddress">The address they sent from.</param>
public sealed record SmtpSettingsDeleted(string Host, string FromAddress)
{
    /// <summary>The event type and audit action: <c>smtp_settings.deleted</c>.</summary>
    public const string Type = "smtp_settings.deleted";

    /// <summary>The event's definition, registered by the Email module.</summary>
    public static EventDefinition<SmtpSettingsDeleted> Definition { get; } = new(
        Type,
        "The SMTP settings were removed",
        "Sent when an admin removes the instance's SMTP settings and their saved password. Auth emails cannot be sent until settings are saved again.",
        OrvanoJsonContext.Default.SmtpSettingsDeleted);
}

/// <summary>The payload of the <c>auth_template.updated</c> event.</summary>
/// <param name="ProjectId">The project whose template changed.</param>
/// <param name="Kind"><c>verification</c>, <c>magic_link</c>, <c>passcode</c> or <c>password_reset</c>.</param>
/// <param name="Changed">The names of the fields this save sent.</param>
public sealed record AuthTemplateUpdated(ProjectId ProjectId, string Kind, IReadOnlyList<string> Changed)
{
    /// <summary>The event type and audit action: <c>auth_template.updated</c>.</summary>
    public const string Type = "auth_template.updated";

    /// <summary>The event's definition, registered by the Email module.</summary>
    public static EventDefinition<AuthTemplateUpdated> Definition { get; } = new(
        Type,
        "An auth email template was edited",
        "Sent when a developer or admin saves the project's own version of one of the four auth emails. Emails sent from then on use it.",
        OrvanoJsonContext.Default.AuthTemplateUpdated);
}

/// <summary>The payload of the <c>auth_template.reset</c> event.</summary>
/// <param name="ProjectId">The project whose template was reset.</param>
/// <param name="Kind"><c>verification</c>, <c>magic_link</c>, <c>passcode</c> or <c>password_reset</c>.</param>
public sealed record AuthTemplateReset(ProjectId ProjectId, string Kind)
{
    /// <summary>The event type and audit action: <c>auth_template.reset</c>.</summary>
    public const string Type = "auth_template.reset";

    /// <summary>The event's definition, registered by the Email module.</summary>
    public static EventDefinition<AuthTemplateReset> Definition { get; } = new(
        Type,
        "An auth email template was reset",
        "Sent when a developer or admin removes the project's own version of an auth email, so the built in default is used again.",
        OrvanoJsonContext.Default.AuthTemplateReset);
}
