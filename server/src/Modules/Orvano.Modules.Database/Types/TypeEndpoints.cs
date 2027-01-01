using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Database.Databases;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Types;

/// <summary>A generated types file for one database's schema.</summary>
/// <param name="Lang">The language: <c>ts</c>, <c>dart</c> or <c>cs</c>.</param>
/// <param name="SchemaVersion">The schema version the file was generated from (0 before any migration).</param>
/// <param name="FileName">The usual file name: <c>orvano-types.ts</c>, <c>orvano_types.dart</c> or <c>OrvanoTypes.cs</c>.</param>
/// <param name="Content">The file's text, with <c>\n</c> line ends and one final newline. Its first line names the schema version.</param>
internal sealed record DbTypes(string Lang, int SchemaVersion, string FileName, string Content);

/// <summary><c>GET /v1/db/{database}/types</c> (spec 0036, AC-1; spec 0094): a database's row types in TypeScript, Dart or C#.</summary>
internal static class TypeEndpoints
{
    private const string GenerateTypesTool = """
        Generate the project's row types from its live schema, so the code you write uses real table and column names and types. Pass lang ts for a TypeScript file, dart for a Dart file or cs for a C# file. The answer holds file_name (orvano-types.ts, orvano_types.dart or OrvanoTypes.cs), schema_version and content, the whole file: write content to that file in the app, replacing the old one. Call it again after every applied migration. It is the same file orvano types writes.
        """;

    public static void Map(RouteGroupBuilder db)
    {
        db.MapGet("/types", GetTypesAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("schema.types")
            .WithSummary("Generate a database's row types from its live schema, as a TypeScript (lang=ts), Dart (lang=dart) or C# (lang=cs) file. This is what `orvano types` writes.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound)
            .McpTool("generate_types", "Generate row types", GenerateTypesTool);
    }

    private static async Task<Results<Ok<DbTypes>, ProblemResult>> GetTypesAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        [FromQuery(Name = "lang"), Required] string? lang,
        HttpContext context,
        ITenantContext tenant,
        ISchemaTypes types,
        DatabaseDirectory databases,
        CancellationToken cancellationToken)
    {
        var sent = context.Request.Query["lang"];
        if (sent.Count == 0)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("query", "lang", "required", "lang is required: ts, dart or cs."));
        }

        TypesLanguage? language = sent.Count == 1 ? lang switch
        {
            "ts" => TypesLanguage.TypeScript,
            "dart" => TypesLanguage.Dart,
            "cs" => TypesLanguage.CSharp,
            _ => null,
        } : null;
        if (language is not { } chosen)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("query", "lang", "invalid_value", "lang is ts, dart or cs, given once."));
        }

        var projectId = tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");
        var target = await databases.ResolveAsync(projectId, databaseName, cancellationToken).ConfigureAwait(false);
        var generated = await types.GenerateAsync(projectId, target.Id, chosen, cancellationToken).ConfigureAwait(false);
        // A database with no schema document reads as version 0: a new one, or one deleted after its name was resolved.
        if (generated.SchemaVersion == 0 && await databases.IsGoneAsync(target, cancellationToken).ConfigureAwait(false))
        {
            throw DatabaseDirectory.NotFound(target.Name);
        }

        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new DbTypes(sent[0]!, generated.SchemaVersion, generated.FileName, generated.Content));
    }
}
