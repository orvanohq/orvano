using System.Text.Json;

namespace Orvano.Wire.DryRun;

/// <summary>The answer to a dry run: what the real call would have sent, and what it would have changed.</summary>
/// <param name="DryRun">Always <c>true</c>.</param>
/// <param name="Status">The status the real call would send.</param>
/// <param name="Result">The body the real call would send, or null when it sends none or no JSON.</param>
/// <param name="Effects">What the real call would have changed.</param>
public sealed record DryRunResult(bool DryRun, int Status, JsonElement? Result, DryRunEffects Effects);

/// <summary>The effects of a dry run. Each list is always present, empty when there is nothing.</summary>
/// <param name="Events">Every event the call would have published.</param>
/// <param name="Sql">Statements the call would have run outside its own transaction.</param>
/// <param name="Files">Files the call would have changed.</param>
public sealed record DryRunEffects(IReadOnlyList<DryRunEvent> Events, IReadOnlyList<string> Sql, IReadOnlyList<DryRunFile> Files);

/// <summary>An event a dry run would have published.</summary>
/// <param name="Type">The event type, such as <c>project.created</c>.</param>
/// <param name="Payload">The event's payload.</param>
public sealed record DryRunEvent(string Type, JsonElement Payload);

/// <summary>A file a dry run would have changed.</summary>
/// <param name="Path">The file's path.</param>
/// <param name="Change"><c>create</c>, <c>update</c> or <c>delete</c>.</param>
public sealed record DryRunFile(string Path, string Change);
