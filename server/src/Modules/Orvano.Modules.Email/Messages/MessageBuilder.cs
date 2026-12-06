using MimeKit;
using MimeKit.Utils;
using Orvano.Modules.Email.Smtp;

namespace Orvano.Modules.Email.Messages;

/// <summary>A rendered email, ready to become a MIME message.</summary>
internal sealed record RenderedEmail(string Subject, string Text, string Html);

/// <summary>
/// Builds the MIME message of every email (spec 0017, AC-11): <c>multipart/alternative</c> with the text part first and
/// the HTML part second, both <c>UTF-8</c>, and <c>From</c>, <c>To</c>, <c>Subject</c>, <c>Date</c>, <c>Message-ID</c>
/// and <c>Auto-Submitted: auto-generated</c>. Names and addresses go through MimeKit's types, never concatenated.
/// </summary>
internal static class MessageBuilder
{
    public static MimeMessage Build(string? fromName, string fromAddress, string to, RenderedEmail email, string messageId, DateTimeOffset date)
    {
        ArgumentNullException.ThrowIfNull(email);
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(fromName ?? "", fromAddress));
        message.To.Add(new MailboxAddress("", to));
        message.Subject = email.Subject;
        message.Date = date;
        message.MessageId = messageId;
        message.Headers.Add("Auto-Submitted", "auto-generated");
        var text = new TextPart("plain");
        text.SetText("utf-8", email.Text);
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
