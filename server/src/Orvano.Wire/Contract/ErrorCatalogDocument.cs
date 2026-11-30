using System.Text.Json;

namespace Orvano.Wire.Contract;

/// <summary>The error catalog: <c>contract/errors.yaml</c> and <c>GET /v1/contract/errors</c> (spec 0007).</summary>
/// <param name="Version">Raised only when the shape of this document changes.</param>
/// <param name="TypeBase">The start of every problem's <c>type</c>.</param>
/// <param name="Problem">The JSON Schema of the problem body.</param>
/// <param name="Errors">Every error code the instance can answer with, sorted by code.</param>
public sealed record ErrorCatalogDocument(int Version, string TypeBase, JsonElement Problem, IReadOnlyList<ErrorCatalogEntry> Errors);

/// <summary>One error code in the catalog.</summary>
/// <param name="Code">The stable <c>&lt;area&gt;.&lt;reason&gt;</c> code.</param>
/// <param name="Status">The HTTP status it always answers with.</param>
/// <param name="Title">A short, fixed summary.</param>
/// <param name="Description">When the code is sent. A span between backticks is code.</param>
/// <param name="DefaultHint">The hint when the endpoint gives none.</param>
/// <param name="DocsPath">The docs path that explains it, never a full URL. The instance adds its docs base URL.</param>
/// <param name="Type">The problem <c>type</c>: the type base plus the code.</param>
public sealed record ErrorCatalogEntry(string Code, int Status, string Title, string Description, string DefaultHint, string DocsPath, string Type);
