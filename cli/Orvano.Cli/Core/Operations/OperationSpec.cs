namespace Orvano.Cli.Core.Operations;

/// <summary>How the runtime reads a flag's value (spec 0070, AC-5, AC-6).</summary>
internal enum FieldKind
{
    String,
    Integer,
    Boolean,
    Enum,
    StringArray,
    Json,
    Secret,
}

/// <summary>A query parameter or a top level body property of a generated command, as a flag.</summary>
/// <param name="Name">The wire name.</param>
/// <param name="Flag">The flag without its dashes; a secret's flag is this plus <c>-file</c>, a boolean's false form <c>no-</c> plus this.</param>
/// <param name="Kind">How the value is read.</param>
/// <param name="Values">An enum's values, else empty.</param>
/// <param name="Required">Whether the operation needs it.</param>
/// <param name="Description">The contract's description, or empty.</param>
internal sealed record FieldSpec(string Name, string Flag, FieldKind Kind, IReadOnlyList<string> Values, bool Required, string Description);

/// <summary>A path parameter, as a positional argument.</summary>
/// <param name="Name">The path parameter's name.</param>
/// <param name="Integer">Whether the path takes a whole number.</param>
/// <param name="Description">The contract's description, or empty.</param>
internal sealed record ArgumentSpec(string Name, bool Integer, string Description);

/// <summary>The operation an agent token calls instead (spec 0070, AC-12), with the same path parameters.</summary>
internal sealed record AgentSpec(string Id, string Method, string Path);

/// <summary>A group command the generated paths pass through, with its help line.</summary>
internal sealed record GroupSpec(string Path, string Description);

/// <summary>One generated command (spec 0070, AC-3): everything the runtime needs to build and run it.</summary>
internal sealed record OperationSpec
{
    public required string Id { get; init; }

    public required string Method { get; init; }

    /// <summary>The path template, such as <c>/v1/storage/buckets/{bucket}</c>.</summary>
    public required string Path { get; init; }

    /// <summary>The command path words, such as <c>storage buckets get</c>.</summary>
    public required IReadOnlyList<string> Command { get; init; }

    public required string Summary { get; init; }

    public required IReadOnlyList<ArgumentSpec> Arguments { get; init; }

    public required IReadOnlyList<FieldSpec> Query { get; init; }

    /// <summary>The body's top level fields, or null when the operation takes no body.</summary>
    public IReadOnlyList<FieldSpec>? Body { get; init; }

    /// <summary>Whether the operation acts in a project (it sends <c>Orvano-Project</c>).</summary>
    public required bool NeedsProject { get; init; }

    /// <summary>Whether the change has a dry run (the <c>dry_run</c> hint).</summary>
    public required bool DryRun { get; init; }

    /// <summary>Whether the change sends an <c>Idempotency-Key</c> (the <c>idempotency_key</c> hint).</summary>
    public required bool IdempotencyKey { get; init; }

    /// <summary>Whether it is a cursor list (<c>--limit</c>, <c>--cursor</c>, <c>--all</c>).</summary>
    public required bool Paged { get; init; }

    /// <summary>Whether the answer holds a secret shown once.</summary>
    public required bool SecretResponse { get; init; }

    /// <summary>Whether it asks for confirmation (a <c>DELETE</c>, or the map's <c>confirm</c>).</summary>
    public required bool Confirm { get; init; }

    public AgentSpec? Agent { get; init; }

    /// <summary>The answer's property that holds the table rows (<c>data</c>), or null for an object.</summary>
    public string? Table { get; init; }

    /// <summary>The table's columns.</summary>
    public required IReadOnlyList<string> Columns { get; init; }

    /// <summary>The command path, words joined by spaces.</summary>
    public string CommandPath => string.Join(' ', Command);

    /// <summary>Whether this is a change (anything but a <c>GET</c>).</summary>
    public bool IsChange => Method != "GET";
}
