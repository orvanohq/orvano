using Orvano.Contracts;
using Orvano.Infrastructure.Redaction;

namespace Orvano.Modules.Logs.Writing;

/// <summary>
/// The last step before an entry is stored (spec 0065, AC-4): its message and every string in its fields pass
/// <see cref="CredentialPatterns"/>, and a sensitive member's whole value is blanked. A function line has already passed
/// spec 0062's exact value pass; running the patterns again changes nothing it already blanked.
/// </summary>
internal static class EntryRedaction
{
    public static TenantLogEntry Apply(TenantLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var message = CredentialPatterns.Redact(entry.Message);
        var fields = entry.FieldsJson is { } json ? CredentialPatterns.RedactJson(json) : null;
        return ReferenceEquals(message, entry.Message) && fields == entry.FieldsJson ? entry : entry.WithText(message, fields);
    }
}
