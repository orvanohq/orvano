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

// The sending and topic events of spec 0054 ("Events"). None holds an address, a body, a token or a password; users
// are named by ID only.

/// <summary>The payload of the <c>email_topic.created</c>, <c>email_topic.updated</c> and <c>email_topic.deleted</c> events.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="TopicId">The topic.</param>
/// <param name="Key">The topic's key, such as <c>news</c>. It never changes.</param>
/// <param name="Changed">For an update, the names of the fields that changed; empty otherwise.</param>
public sealed record EmailTopicChanged(ProjectId ProjectId, EmailTopicId TopicId, string Key, IReadOnlyList<string> Changed)
{
    /// <summary>The type of a created topic.</summary>
    public const string CreatedType = "email_topic.created";

    /// <summary>The type of a changed topic.</summary>
    public const string UpdatedType = "email_topic.updated";

    /// <summary>The type of a deleted topic.</summary>
    public const string DeletedType = "email_topic.deleted";

    /// <summary><c>email_topic.created</c>, registered by the Email module.</summary>
    public static EventDefinition<EmailTopicChanged> Created { get; } = new(
        CreatedType,
        "An email topic was created",
        "Sent when a server key or a developer creates an email topic users can subscribe to, such as news.",
        OrvanoJsonContext.Default.EmailTopicChanged);

    /// <summary><c>email_topic.updated</c>, registered by the Email module.</summary>
    public static EventDefinition<EmailTopicChanged> Updated { get; } = new(
        UpdatedType,
        "An email topic was changed",
        "Sent when a topic's name, description or self service flag changes. changed names the fields.",
        OrvanoJsonContext.Default.EmailTopicChanged);

    /// <summary><c>email_topic.deleted</c>, registered by the Email module.</summary>
    public static EventDefinition<EmailTopicChanged> Deleted { get; } = new(
        DeletedType,
        "An email topic was deleted",
        "Sent when a topic is deleted, with every subscription it had. Queued emails to it are skipped.",
        OrvanoJsonContext.Default.EmailTopicChanged);
}

/// <summary>The payload of the <c>topic_subscription.subscribed</c>, <c>topic_subscription.opted_out</c> and <c>topic_subscription.removed</c> events.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="TopicId">The topic.</param>
/// <param name="Topic">The topic's key.</param>
/// <param name="UserId">The user.</param>
/// <param name="ChangedBy">Who made the change: <c>user</c> (in the app), <c>link</c> (the unsubscribe link), <c>server</c> (a key) or <c>console</c> (a member).</param>
public sealed record TopicSubscriptionChanged(ProjectId ProjectId, EmailTopicId TopicId, string Topic, UserId UserId, string ChangedBy)
{
    /// <summary>The type of a new subscription.</summary>
    public const string SubscribedType = "topic_subscription.subscribed";

    /// <summary>The type of a user's own opt out.</summary>
    public const string OptedOutType = "topic_subscription.opted_out";

    /// <summary>The type of a subscription a key or a member removed.</summary>
    public const string RemovedType = "topic_subscription.removed";

    /// <summary><c>topic_subscription.subscribed</c>, registered by the Email module.</summary>
    public static EventDefinition<TopicSubscriptionChanged> Subscribed { get; } = new(
        SubscribedType,
        "A user subscribed to an email topic",
        "Sent when a user subscribes to a topic in the app, or a server key subscribes them. changed_by says which.",
        OrvanoJsonContext.Default.TopicSubscriptionChanged);

    /// <summary><c>topic_subscription.opted_out</c>, registered by the Email module.</summary>
    public static EventDefinition<TopicSubscriptionChanged> OptedOut { get; } = new(
        OptedOutType,
        "A user unsubscribed from an email topic",
        "Sent when a user leaves a topic in the app or with the unsubscribe link. Only the user can subscribe again.",
        OrvanoJsonContext.Default.TopicSubscriptionChanged);

    /// <summary><c>topic_subscription.removed</c>, registered by the Email module.</summary>
    public static EventDefinition<TopicSubscriptionChanged> Removed { get; } = new(
        RemovedType,
        "A user was taken off an email topic",
        "Sent when a server key or a developer removes a user's subscription. The user may subscribe again.",
        OrvanoJsonContext.Default.TopicSubscriptionChanged);
}

/// <summary>The payload of the <c>email_send.created</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="SendId">The send.</param>
/// <param name="Topic">The topic's key for a topic send, else <see langword="null"/>.</param>
/// <param name="UserCount">How many users a user send names, else <see langword="null"/>.</param>
/// <param name="Estimated">How many recipients the send was counted as against the daily limit.</param>
/// <param name="Template">The template's key when the send used one, else <see langword="null"/> (spec 0056).</param>
/// <param name="SendAt">When the send goes out: the moment it was made, or the time it was scheduled for (spec 0056).</param>
public sealed record EmailSendCreated(ProjectId ProjectId, EmailSendId SendId, string? Topic, int? UserCount, int Estimated, string? Template, DateTimeOffset SendAt)
{
    /// <summary>The event type and audit action: <c>email_send.created</c>.</summary>
    public const string Type = "email_send.created";

    /// <summary>The event's definition, registered by the Email module.</summary>
    public static EventDefinition<EmailSendCreated> Definition { get; } = new(
        Type,
        "An email was sent to users or a topic",
        "Sent when a server key or a developer sends an email, now or scheduled for send_at. It is queued: each recipient's message goes out in the background.",
        OrvanoJsonContext.Default.EmailSendCreated);
}

/// <summary>The payload of the <c>project_smtp_settings.updated</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Host">The SMTP server.</param>
/// <param name="Port">Its port.</param>
/// <param name="Security"><c>none</c>, <c>starttls</c> or <c>tls</c>.</param>
/// <param name="FromAddress">The address the project's email is sent from.</param>
/// <param name="HasPassword">Whether a password is saved. The password itself never leaves the server.</param>
/// <param name="Changed">The names of the fields this save changed.</param>
public sealed record ProjectSmtpSettingsUpdated(ProjectId ProjectId, string Host, int Port, string Security, string FromAddress, bool HasPassword, IReadOnlyList<string> Changed)
{
    /// <summary>The event type and audit action: <c>project_smtp_settings.updated</c>.</summary>
    public const string Type = "project_smtp_settings.updated";

    /// <summary>The event's definition, registered by the Email module.</summary>
    public static EventDefinition<ProjectSmtpSettingsUpdated> Definition { get; } = new(
        Type,
        "A project's SMTP settings were saved",
        "Sent when an admin saves the project's own SMTP settings, which then send all of the project's email, auth emails included.",
        OrvanoJsonContext.Default.ProjectSmtpSettingsUpdated);
}

/// <summary>The payload of the <c>project_smtp_settings.deleted</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Host">The SMTP server the settings pointed at.</param>
/// <param name="FromAddress">The address they sent from.</param>
public sealed record ProjectSmtpSettingsDeleted(ProjectId ProjectId, string Host, string FromAddress)
{
    /// <summary>The event type and audit action: <c>project_smtp_settings.deleted</c>.</summary>
    public const string Type = "project_smtp_settings.deleted";

    /// <summary>The event's definition, registered by the Email module.</summary>
    public static EventDefinition<ProjectSmtpSettingsDeleted> Definition { get; } = new(
        Type,
        "A project's SMTP settings were removed",
        "Sent when an admin removes the project's own SMTP settings. The project's email then uses the instance's settings.",
        OrvanoJsonContext.Default.ProjectSmtpSettingsDeleted);
}

// The template and cancel events of spec 0056 ("Events"). None holds an address, a body, a variable value or a token.

/// <summary>The payload of the <c>email_template.created</c>, <c>email_template.updated</c> and <c>email_template.deleted</c> events.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="TemplateId">The template.</param>
/// <param name="Key">The template's key, such as <c>order-shipped</c>. It never changes.</param>
/// <param name="Changed">For an update, the names of the fields that changed; empty otherwise.</param>
public sealed record EmailTemplateChanged(ProjectId ProjectId, EmailTemplateId TemplateId, string Key, IReadOnlyList<string> Changed)
{
    /// <summary>The type of a created template.</summary>
    public const string CreatedType = "email_template.created";

    /// <summary>The type of a changed template.</summary>
    public const string UpdatedType = "email_template.updated";

    /// <summary>The type of a deleted template.</summary>
    public const string DeletedType = "email_template.deleted";

    /// <summary><c>email_template.created</c>, registered by the Email module.</summary>
    public static EventDefinition<EmailTemplateChanged> Created { get; } = new(
        CreatedType,
        "An email template was created",
        "Sent when a server key or a developer creates an app email template that sends can use by its key.",
        OrvanoJsonContext.Default.EmailTemplateChanged);

    /// <summary><c>email_template.updated</c>, registered by the Email module.</summary>
    public static EventDefinition<EmailTemplateChanged> Updated { get; } = new(
        UpdatedType,
        "An email template was changed",
        "Sent when a template's name, description, subject, text or HTML changes. changed names the fields. Sends already made keep their copy.",
        OrvanoJsonContext.Default.EmailTemplateChanged);

    /// <summary><c>email_template.deleted</c>, registered by the Email module.</summary>
    public static EventDefinition<EmailTemplateChanged> Deleted { get; } = new(
        DeletedType,
        "An email template was deleted",
        "Sent when a template is deleted. Sends already made with it still go out with their copy.",
        OrvanoJsonContext.Default.EmailTemplateChanged);
}

/// <summary>The payload of the <c>email_send.canceled</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="SendId">The send.</param>
/// <param name="Reason">
/// Why: <c>caller</c> (a key or a member canceled it), <c>creator_lost_access</c> (its key was revoked or its member can no
/// longer send), <c>limit_reached</c> (its topic grew past the daily limit), <c>too_late</c> (it could not start within 24
/// hours of its time) or <c>dispatch_failed</c> (it could not be started).
/// </param>
public sealed record EmailSendCanceled(ProjectId ProjectId, EmailSendId SendId, string Reason)
{
    /// <summary>The event type and audit action: <c>email_send.canceled</c>.</summary>
    public const string Type = "email_send.canceled";

    /// <summary>The event's definition, registered by the Email module.</summary>
    public static EventDefinition<EmailSendCanceled> Definition { get; } = new(
        Type,
        "A send was canceled before it went out",
        "Sent when a scheduled or queued send is canceled before any email of it is made: by a caller, or by Orvano when its time comes and its creator may no longer send, the daily limit is reached, or it cannot start. reason says which.",
        OrvanoJsonContext.Default.EmailSendCanceled);
}
