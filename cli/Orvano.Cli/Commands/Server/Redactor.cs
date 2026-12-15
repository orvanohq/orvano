using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// Replaces every secret of a run with <c>[redacted]</c> (spec 0089, AC-17): the generated values, the setup token and
/// the passwords. Every line <c>orvano server init</c> writes, Compose's passed through output and every error pass it.
/// </summary>
internal sealed class Redactor
{
    public const string Mask = "[redacted]";

    private readonly List<string> _secrets = [];
    private readonly Lock _lock = new();

    /// <summary>
    /// Adds a value to hide, with its JSON escaped and URL encoded forms when those differ (a password with a quote, a
    /// backslash or a non ASCII letter in an error body or a URL). Values shorter than 6 characters are left out, since
    /// they would hide ordinary words.
    /// </summary>
    public void Add(string? secret)
    {
        if (secret is not { Length: >= 6 })
        {
            return;
        }

        // JSON as System.Text.Json writes it by default (\u0022) and relaxed (\"), as a server's error body may hold it.
        string[] forms =
        [
            secret, JsonEncodedText.Encode(secret).ToString(), JsonEncodedText.Encode(secret, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
            Uri.EscapeDataString(secret),
        ];
        lock (_lock)
        {
            foreach (var form in forms.Distinct(StringComparer.Ordinal))
            {
                if (!_secrets.Contains(form, StringComparer.Ordinal))
                {
                    _secrets.Add(form);
                }
            }

            // Longest first, so a secret that holds another is hidden whole.
            _secrets.Sort((a, b) => b.Length.CompareTo(a.Length));
        }
    }

    public string Clean(string text)
    {
        lock (_lock)
        {
            foreach (var secret in _secrets)
            {
                text = text.Replace(secret, Mask, StringComparison.Ordinal);
            }
        }

        return text;
    }

    public string? CleanOrNull(string? text) => text is null ? null : Clean(text);

    /// <summary>The same error with every secret hidden in its text.</summary>
    public CliException Clean(CliException error) =>
        new(error.Code, Clean(error.Detail), CleanOrNull(error.Hint), error.ExitCode, error.Status, error.RequestId, error.DocsUrl, Clean(error.Title),
            [.. error.Errors.Select(field => field with { Detail = Clean(field.Detail) })], error.RetryAfter);

    /// <summary>A writer that hides every secret in each line before it reaches <paramref name="inner"/>.</summary>
    public TextWriter Wrap(TextWriter inner) => new CleanWriter(this, inner);

    private sealed class CleanWriter(Redactor redactor, TextWriter inner) : TextWriter
    {
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            if (value == '\n')
            {
                inner.Write(redactor.Clean(_line.ToString()));
                inner.Write('\n');
                inner.Flush();
                _line.Clear();
                return;
            }

            _line.Append(value);
        }

        public override void Write(string? value)
        {
            foreach (var c in value ?? "")
            {
                Write(c);
            }
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            Write('\n');
        }

        public override void Flush()
        {
            if (_line.Length > 0)
            {
                inner.Write(redactor.Clean(_line.ToString()));
                _line.Clear();
            }

            inner.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Flush();
            }

            base.Dispose(disposing);
        }
    }
}
