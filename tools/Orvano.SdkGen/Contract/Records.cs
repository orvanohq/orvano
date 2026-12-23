using System.Text.Json.Nodes;

namespace Orvano.SdkGen.Contract;

/// <summary>Which SDK surface an operation belongs to: the <c>surface</c> of its <c>x-orvano-sdk</c> hint.</summary>
internal enum Surface
{
    Client,
    Server,
    Management,
}

/// <summary>Whether <c>Orvano-Project</c> applies: the fixed parameters <c>Project</c> and <c>ProjectOptional</c>.</summary>
internal enum ProjectScope
{
    None,
    Optional,
    Required,
}

/// <summary>Where a parameter travels.</summary>
internal enum ParameterLocation
{
    Path,
    Query,
    Header,
}

/// <summary>The scalar kinds of the contract.</summary>
internal enum ScalarKind
{
    String,
    DateTime,
    Integer,
    Number,
    Boolean,
}

/// <summary>A type as the contract says it, before any language casts it.</summary>
internal abstract record TypeRef;

/// <summary><c>string</c>, <c>integer</c>, <c>number</c>, <c>boolean</c>, or a <c>date-time</c> string.</summary>
internal sealed record ScalarType(ScalarKind Kind) : TypeRef;

/// <summary>A <c>$ref</c> to a schema under <c>#/components/schemas/</c>.</summary>
internal sealed record NamedType(string SchemaName) : TypeRef;

/// <summary><c>type: array</c>.</summary>
internal sealed record ArrayType(TypeRef Item) : TypeRef;

/// <summary>
/// <c>type: string</c> with <c>format: binary</c>: raw bytes. Accepted only as a property of a <c>multipart/form-data</c>
/// body (spec 0041); a binary answer is <see cref="ResponseKind.Binary"/>.
/// </summary>
internal sealed record BinaryType : TypeRef
{
    public static readonly BinaryType Instance = new();
}

/// <summary>The empty schema <c>{}</c>: any JSON value.</summary>
internal sealed record UnknownType : TypeRef
{
    public static readonly UnknownType Instance = new();
}

/// <summary>An inline string <c>enum</c>.</summary>
internal sealed record InlineEnumType(IReadOnlyList<string> Values) : TypeRef
{
    public bool Equals(InlineEnumType? other) => other is not null && Values.SequenceEqual(other.Values, StringComparer.Ordinal);

    public override int GetHashCode() => Values.Count;
}

/// <summary>A type that may also be <c>null</c>.</summary>
internal sealed record NullableType(TypeRef Inner) : TypeRef;

/// <summary>A named schema under <c>#/components/schemas/</c> that a target reaches.</summary>
internal abstract record SchemaRecord(string Name, string? Description);

/// <summary>One property of an object schema, under its wire name.</summary>
/// <param name="WireName">The name on the wire.</param>
/// <param name="Type">The property's type.</param>
/// <param name="Required">Whether the schema lists it as required.</param>
/// <param name="Description">The contract's description.</param>
/// <param name="Secret">
/// Whether the contract marks it a secret input (<c>writeOnly</c> with <c>format: password</c>): the CLI takes it only from
/// a file or standard input (spec 0070, AC-6).
/// </param>
internal sealed record PropertyRecord(string WireName, TypeRef Type, bool Required, string? Description, bool Secret = false);

/// <summary><c>type: object</c> with its properties in contract order.</summary>
internal sealed record ObjectSchema(string Name, string? Description, IReadOnlyList<PropertyRecord> Properties)
    : SchemaRecord(Name, Description);

/// <summary>
/// A named free form object (<c>type: object</c>, <c>additionalProperties: true</c>, no properties): a map of JSON
/// values, such as a row of a project's table (spec 0032).
/// </summary>
internal sealed record MapSchema(string Name, string? Description)
    : SchemaRecord(Name, Description);

/// <summary>A named string schema: a typed ID when its pattern says so, else a plain alias.</summary>
internal sealed record StringSchema(string Name, string? Description, string? Pattern, ScalarKind Kind)
    : SchemaRecord(Name, Description);

/// <summary>A named string enum.</summary>
internal sealed record EnumSchema(string Name, string? Description, IReadOnlyList<string> Values)
    : SchemaRecord(Name, Description);

/// <summary>A parameter that becomes part of a method: path, query and operation header parameters, paging included.</summary>
internal sealed record ParameterRecord(string Name, ParameterLocation Location, bool Required, string? Description, TypeRef Type, string Pointer);

/// <summary>What the one success answer holds.</summary>
internal enum ResponseKind
{
    /// <summary>A <c>$ref</c> to an object schema.</summary>
    Model,

    /// <summary>A <c>$ref</c> to a page schema of a <c>pagination: cursor</c> operation.</summary>
    Page,

    /// <summary>The empty schema <c>{}</c>.</summary>
    Unknown,

    /// <summary><c>204</c> or <c>202</c> with no content.</summary>
    NoContent,

    /// <summary><c>200</c> with <c>application/octet-stream</c> and a binary string: the bytes (spec 0041).</summary>
    Binary,
}

/// <summary>How a request body travels.</summary>
internal enum BodyKind
{
    /// <summary><c>application/json</c>.</summary>
    Json,

    /// <summary>
    /// <c>multipart/form-data</c> (spec 0041): one part per property; a binary property is the file, an object or map
    /// property is JSON (its <c>encoding</c> says <c>application/json</c>), anything else is text.
    /// </summary>
    Form,
}

/// <summary>The one success answer of an operation.</summary>
/// <param name="Kind">What it holds.</param>
/// <param name="SchemaName">The model for <see cref="ResponseKind.Model"/>, the page item for <see cref="ResponseKind.Page"/>.</param>
/// <param name="PageSchema">The page schema itself, for <see cref="ResponseKind.Page"/>.</param>
internal sealed record ResponseShape(ResponseKind Kind, string? SchemaName, string? PageSchema = null);

/// <summary>One operation of <c>openapi.json</c> with its hint, read and judged.</summary>
internal sealed record OperationRecord
{
    public required string Id { get; init; }
    public required string Group { get; init; }
    public required string Method { get; init; }
    public required Surface Surface { get; init; }
    public required bool Cursor { get; init; }
    public required bool IdempotencyKey { get; init; }
    public required bool DryRun { get; init; }
    public required bool SecretResponse { get; init; }
    public required string HttpMethod { get; init; }
    public required string Path { get; init; }
    public required string Summary { get; init; }
    public string? Description { get; init; }
    public string? Role { get; init; }
    public string? Scope { get; init; }
    public required IReadOnlyList<string> Errors { get; init; }
    public required bool Authenticated { get; init; }
    public required ProjectScope ProjectScope { get; init; }
    public required IReadOnlyList<ParameterRecord> Parameters { get; init; }
    public string? BodySchema { get; init; }
    public BodyKind BodyKind { get; init; }
    public bool BodyRequired { get; init; }
    public required ResponseShape Response { get; init; }
    public required string Pointer { get; init; }

    /// <summary>The place of the operation in the contract, so services and methods keep the contract order.</summary>
    public int Position { get; init; }

    public IEnumerable<ParameterRecord> PathParameters => Parameters.Where(p => p.Location == ParameterLocation.Path);

    /// <summary>Query and operation header parameters: the ones a parameters object or named parameters carry.</summary>
    public IEnumerable<ParameterRecord> OtherParameters => Parameters.Where(p => p.Location != ParameterLocation.Path);

    public override string ToString() => Id;
}

/// <summary>One entry of <c>errors.yaml</c>.</summary>
internal sealed record ErrorRecord(string Code, int Status, string Title);

/// <summary>One entry of <c>events.yaml</c>. No target writes events in this feature (AC-15).</summary>
/// <param name="Type">The event type.</param>
/// <param name="Summary">One line saying what happened.</param>
/// <param name="Description">When it is sent.</param>
/// <param name="Resource">What its resource names, or null.</param>
/// <param name="Fields">The names of its payload's fields.</param>
internal sealed record EventRecord(string Type, string? Summary, string? Description, string? Resource, IReadOnlyList<string> Fields);

/// <summary>The three contract files, read and judged.</summary>
/// <param name="Operations">The operations an SDK method wraps.</param>
/// <param name="Schemas">Every named schema.</param>
/// <param name="Errors">The error catalog.</param>
/// <param name="Events">The event catalog.</param>
/// <param name="Document">The OpenAPI document itself, for the API reference (spec 0099), which shows every operation.</param>
internal sealed record ContractSet(
    IReadOnlyList<OperationRecord> Operations,
    IReadOnlyDictionary<string, SchemaRecord> Schemas,
    IReadOnlyList<ErrorRecord> Errors,
    IReadOnlyList<EventRecord> Events,
    JsonObject Document);

/// <summary>One thing wrong in the contract, printed as <c>&lt;file&gt;#&lt;JSON pointer&gt;: &lt;what is wrong&gt;</c>.</summary>
internal sealed record ContractProblem(string File, string Pointer, string Message)
{
    public override string ToString() => $"{File}#{Pointer}: {Message}";
}
