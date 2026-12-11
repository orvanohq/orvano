using MimeKit;
using MimeKit.Utils;
using Orvano.Modules.Email.Smtp;

namespace Orvano.Modules.Email.Messages;

/// <summary>A rendered email, ready to become a MIME message.</summary>
internal sealed record RenderedEmail(string Subject, string Text, string Html);

/// <summary>What a send message adds to the headers (spec 0054).</summary>
/// <param name="ReplyTo">The <c>Reply-To</c> address, or <see langword="null"/>.</param>
/// <param name="ListUnsubscribe">The one click unsubscribe URL of a topic email (RFC 8058), or <see langword="null"/>.</param>
/// <param name="ListId">The <c>List-Id</c> of a topic email, without the angle brackets, or <see langword="null"/>.</param>
internal sealed record MessageExtras(string? ReplyTo, string? ListUnsubscribe, string? ListId);

/// <summary>
/// Builds the MIME message of every email (spec 0017, AC-11): <c>multipart/alternative</c> with the text part first and
/// the HTML part second, both <c>UTF-8</c>, and <c>From</c>, <c>To</c>, <c>Subject</c>, <c>Date</c>, <c>Message-ID</c>
/// and <c>Auto-Submitted: auto-generated</c>. Names and addresses go through MimeKit's types, never concatenated.
/// </summary>
internal static class MessageBuilder
{
    /// <summary>
    /// Builds the message. An empty <see cref="RenderedEmail.Html"/> gives a text only message (spec 0054, AC-15);
    /// <paramref name="extras"/> adds a <c>Reply-To</c> and the list headers of a topic email (AC-18).
    /// </summary>
    public static MimeMessage Build(string? fromName, string fromAddress, string to, RenderedEmail email, string messageId, DateTimeOffset date, MessageExtras? extras = null)
    {
        ArgumentNullException.ThrowIfNull(email);
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(fromName ?? "", fromAddress));
        message.To.Add(new MailboxAddress("", to));
        message.Subject = email.Subject;
        message.Date = date;
        message.MessageId = messageId;
        message.Headers.Add("Auto-Submitted", "auto-generated");
        if (extras?.ReplyTo is { } replyTo)
        {
            message.ReplyTo.Add(new MailboxAddress("", replyTo));
        }

        if (extras?.ListUnsubscribe is { } unsubscribe)
        {
            message.Headers.Add("List-Unsubscribe", $"<{unsubscribe}>");
            message.Headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
        }

        if (extras?.ListId is { } listId)
        {
            message.Headers.Add("List-Id", $"<{listId}>");
        }

        var text = new TextPart("plain");
        text.SetText("utf-8", email.Text);
        if (email.Html.Length == 0)
        {
            message.Body = text;
            return message;
        }

        var html = new TextPart("html");
        html.SetText("utf-8", email.Html);
        message.Body = new MultipartAlternative { text, html };
        return message;
    }

    /// <summary>A fresh <c>Message-ID</c> on the from address's domain, for a test send.</summary>
    public static string FreshMessageId(string fromAddress) => MimeUtils.GenerateMessageId(EmailAddressRule.DomainOf(fromAddress));

    /// <summary>The <c>Message-ID</c> of an auth email: its <c>eml_</c> ID on the from address's domain, the same on every retry.</summary>
    public static string AuthMessageId(Wire.Ids.EmailId id, string fromAddress) => $"{id}@{EmailAddressRule.DomainOf(fromAddress)}";
}
