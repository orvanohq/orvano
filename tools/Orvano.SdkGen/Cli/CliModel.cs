using Orvano.SdkGen.Contract;

namespace Orvano.SdkGen.Cli;

/// <summary>How the CLI runtime reads a flag's value (spec 0070, AC-5, AC-6).</summary>
internal enum CliFieldKind
{
    String,
    Integer,
    Boolean,
    Enum,
    StringArray,
    Json,
    Secret,
}

/// <summary>A query parameter or a top level body property, as a flag.</summary>
/// <param name="Name">The wire name.</param>
/// <param name="Flag">The flag without its leading dashes (for a secret, the flag before <c>-file</c>).</param>
/// <param name="Kind">How the runtime reads the value.</param>
/// <param name="Values">An enum's values, else empty.</param>
/// <param name="Required">Whether the operation needs it.</param>
/// <param name="Description">The contract's description.</param>
internal sealed record CliField(string Name, string Flag, CliFieldKind Kind, IReadOnlyList<string> Values, bool Required, string? Description);

/// <summary>A path parameter, as a positional argument; <paramref name="Integer"/> when the path takes a whole number.</summary>
internal sealed record CliArgument(string Name, bool Integer, string? Description);

/// <summary>The agent variant of a command (AC-12).</summary>
internal sealed record CliAgentVariant(string Operation, string HttpMethod, string Path);

/// <summary>One generated command (spec 0070, AC-3, AC-4).</summary>
internal sealed record CliCommand
{
    public required OperationRecord Operation { get; init; }
    public required IReadOnlyList<string> Path { get; init; }
    public required IReadOnlyList<CliArgument> Arguments { get; init; }
    public required IReadOnlyList<CliField> Query { get; init; }

    /// <summary>Null when the operation takes no body; empty for a map body that only <c>--data</c> fills.</summary>
    public IReadOnlyList<CliField>? Body { get; init; }

    public required bool Confirm { get; init; }
    public CliAgentVariant? Agent { get; init; }

    /// <summary>The property of the answer that holds the table's rows (<c>data</c>), or null for a plain object.</summary>
    public string? TableProperty { get; init; }

    /// <summary>The table's columns: the map's, or the default of AC-13.</summary>
    public required IReadOnlyList<string> Columns { get; init; }

    public string CommandPath => string.Join(' ', Path);
}

/// <summary>A command path with its help line, for the group commands no hand written command provides.</summary>
internal sealed record CliGroup(string Path, string Description);

/// <summary>An operation the map keeps out of the generated table, and why.</summary>
internal sealed record CliElsewhere(OperationRecord Operation, string? Handwritten, string? None);

/// <summary>The CLI target's model: the generated commands, the hand written paths and the groups (spec 0070).</summary>
internal sealed record CliModel(
    IReadOnlyList<CliCommand> Commands,
    IReadOnlyList<string> HandwrittenPaths,
    IReadOnlyList<CliGroup> Groups,
    IReadOnlyList<CliElsewhere> Elsewhere);
