using System.Text.RegularExpressions;

namespace Orvano.Wire.Errors;

/// <summary>
/// One error code and what it always means: its status, title, description and default hint. A module declares its
/// definitions as static fields and registers them at startup; a problem can only be written for a registered code.
/// Every registered definition is listed in <c>contract/errors.yaml</c> and on the errors docs page.
/// </summary>
/// <param name="Code"><c>&lt;area&gt;.&lt;reason&gt;</c>, both parts lowercase snake_case.</param>
/// <param name="Status">The HTTP status this code always answers with.</param>
/// <param name="Title">A short, fixed summary.</param>
/// <param name="Description">One to three sentences of plain text that say when the code is sent. A span between
/// backticks is code. Never empty.</param>
/// <param name="DefaultHint">The hint used when the caller gives none. Never empty.</param>
/// <param name="DocsPath">A docs path that explains the code better than the errors page, or null for the errors page.</param>
public sealed partial record ErrorDefinition(string Code, int Status, string Title, string Description, string DefaultHint, string? DocsPath = null)
{
    /// <summary>The start of every problem's <c>type</c>.</summary>
    public const string TypeBase = "https://orvano.dev/errors/";

    /// <summary>The problem <c>type</c> for this code.</summary>
    public string Type => TypeBase + Code;

    /// <summary>Whether a code follows the grammar <c>^[a-z][a-z0-9_]*\.[a-z][a-z0-9_]*$</c>.</summary>
    public static bool IsValidCode(string? code) => code is not null && CodeGrammar().IsMatch(code);

    [GeneratedRegex("^[a-z][a-z0-9_]*\\.[a-z][a-z0-9_]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodeGrammar();
}
