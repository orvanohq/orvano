using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Generates a project's row types from its live schema (spec 0036). Implemented by the Database module with the same
/// code <c>GET /v1/db/{database}/types</c> runs. The MCP tool <c>generate_types</c> (feature 39) calls it in process.
/// </summary>
public interface ISchemaTypes
{
    /// <summary>
    /// The types file for the project's schema at its current version. It checks no caller (the caller has already
    /// authorized and resolved the project) and not that the project exists: a project with no schema row answers schema
    /// version 0 and a file with no table.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="database">The database whose tables to write (spec 0094).</param>
    /// <param name="language">The language to write.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<GeneratedTypes> GenerateAsync(ProjectId project, DatabaseId database, TypesLanguage language, CancellationToken cancellationToken);
}

/// <summary>The languages <see cref="ISchemaTypes"/> writes.</summary>
public enum TypesLanguage
{
    /// <summary>TypeScript, <c>orvano-types.ts</c>, for <c>createClient&lt;Database&gt;</c>.</summary>
    TypeScript,

    /// <summary>Dart, <c>orvano_types.dart</c>, for <c>orvano.db.table(Tables.posts)</c>.</summary>
    Dart,

    /// <summary>C#, <c>OrvanoTypes.cs</c>, for <c>orvano.Db.Table(Tables.Posts)</c> (spec 0073).</summary>
    CSharp,
}

/// <summary>A generated types file.</summary>
/// <param name="Language">Its language.</param>
/// <param name="SchemaVersion">The schema version it was generated from (0 before any migration).</param>
/// <param name="FileName">Its usual file name: <c>orvano-types.ts</c>, <c>orvano_types.dart</c> or <c>OrvanoTypes.cs</c>.</param>
/// <param name="Content">The file's text: <c>\n</c> line ends and one final newline.</param>
public sealed record GeneratedTypes(TypesLanguage Language, int SchemaVersion, string FileName, string Content);
