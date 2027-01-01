using Orvano.Modules.Email.Smtp;

namespace Orvano.Modules.Email.Messages;

/// <summary>
/// Keeps a recipient's address out of a send message's stored SMTP error (spec 0056, AC-16): every occurrence of the
/// address, in any letter case, becomes <c>&lt;recipient&gt;</c>, and so does its local part when it has 4 or more
/// characters (a shorter one is too likely to hit ordinary words). The result keeps spec 0017's 1,000 character cap.
/// </summary>
internal static class RecipientRedaction
{
    public const string Mark = "<recipient>";
    public const int MinLocalPart = 4;
    public const int MaxError = 1000;

    public static string Apply(string error, string address)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentException.ThrowIfNullOrEmpty(address);
        var text = error.Replace(address, Mark, StringComparison.OrdinalIgnoreCase);
        var at = address.LastIndexOf('@');
        var local = at > 0 ? address[..at] : address;
        if (local.Length >= MinLocalPart)
        {
            text = text.Replace(local, Mark, StringComparison.OrdinalIgnoreCase);
        }

        return SmtpFailure.Cut(text, MaxError);
    }
}
