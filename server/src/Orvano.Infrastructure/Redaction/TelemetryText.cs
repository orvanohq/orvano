using System.Text.RegularExpressions;

namespace Orvano.Infrastructure.Redaction;

/// <summary>
/// The text redactor exported log records pass (spec 0093, AC-12): <see cref="CredentialPatterns.Redact"/>, then every
/// email address becomes <c>[email]</c>. Linear time (<see cref="RegexOptions.NonBacktracking"/>). Pure.
/// </summary>
public static class TelemetryText
{
    /// <summary>What a hidden email address is shown as.</summary>
    public const string Email = "[email]";

    private static readonly Regex EmailPattern = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    /// <summary>The text with every credential pattern and email address blanked.</summary>
    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length == 0 ? text : EmailPattern.Replace(CredentialPatterns.Redact(text), Email);
    }
}
