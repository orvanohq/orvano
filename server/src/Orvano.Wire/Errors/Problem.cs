using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Errors;

/// <summary>
/// The body of every error response, sent as <c>application/problem+json</c>. Every field is always present except
/// <see cref="Errors"/>, which is left out when null.
/// </summary>
/// <param name="Type"><c>https://orvano.dev/errors/</c> followed by the code.</param>
/// <param name="Title">A short, fixed summary of the code.</param>
/// <param name="Status">The HTTP status.</param>
/// <param name="Code">The stable <c>&lt;area&gt;.&lt;reason&gt;</c> code. Match on this.</param>
/// <param name="Detail">What went wrong with this request.</param>
/// <param name="Hint">What to do about it.</param>
/// <param name="DocsUrl">The docs page that explains the code.</param>
/// <param name="RequestId">The request's ID, equal to the <c>Orvano-Request-Id</c> header.</param>
/// <param name="Errors">One entry per bad field, for the codes that list them.</param>
public sealed record Problem(
    string Type,
    string Title,
    int Status,
    string Code,
    string Detail,
    string Hint,
    string DocsUrl,
    RequestId RequestId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<FieldError>? Errors);

/// <summary>One bad field in a request.</summary>
/// <param name="In">Where the field is: <c>body</c>, <c>query</c>, <c>path</c> or <c>header</c>.</param>
/// <param name="Field">The field's wire name, such as <c>items[2].email</c>.</param>
/// <param name="Code">What is wrong, such as <c>required</c> or <c>too_long</c>.</param>
/// <param name="Detail">A readable sentence. Never repeats the value that was sent.</param>
public sealed record FieldError(string In, string Field, string Code, string Detail);
