using Orvano.Contracts;

namespace Orvano.Modules.Email.Templates;

/// <summary>
/// The values a template test send uses (spec 0017, "Value sourcing"); the console preview uses the same ones in
/// <c>render.ts</c>.
/// </summary>
internal static class SampleValues
{
    public const string Link = "https://example.com/auth/sample?token=sample";
    public const string Code = "123456";
    public const int ExpiresInMinutes = 15;

    public static IReadOnlyDictionary<string, string> For(AuthEmailKind kind, string appName, string email) =>
        Values(kind, appName, email, kind == AuthEmailKind.Passcode ? Code : Link, ExpiresInMinutes);

    /// <summary>Every variable of one email: the link or the code goes under the kind's required name.</summary>
    public static IReadOnlyDictionary<string, string> Values(AuthEmailKind kind, string appName, string email, string linkOrCode, int expiresInMinutes) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["app_name"] = appName,
            ["email"] = email,
            [TemplateRules.RequiredOf(kind)] = linkOrCode,
            ["expires_in_minutes"] = expiresInMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["expires_in"] = ExpiresIn.Words(expiresInMinutes),
        };
}
