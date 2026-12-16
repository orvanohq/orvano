using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Types;

/// <summary>
/// The one type generator (spec 0036): reads one database's schema document the way <c>schema.get</c> does and writes
/// it in the asked language. <c>schema.types</c> and every in process caller (the MCP tool, feature 39) run this.
/// </summary>
internal sealed class SchemaTypes(NpgsqlDataSource database) : ISchemaTypes
{
    public async Task<GeneratedTypes> GenerateAsync(ProjectId project, DatabaseId databaseId, TypesLanguage language, CancellationToken cancellationToken)
    {
        StoredSchema schema;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await DbMetaSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
            schema = await SchemaStore.ReadAsync(connection, transaction, project, databaseId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return Generate(schema.Version, schema.Document, language);
    }

    /// <summary>The file for one document; pure, so the golden and unit tests call it directly.</summary>
    public static GeneratedTypes Generate(int schemaVersion, SchemaDocument document, TypesLanguage language)
    {
        var model = TypeModel.Build(schemaVersion, document);
        return language switch
        {
            TypesLanguage.TypeScript => new GeneratedTypes(language, schemaVersion, TsTypesWriter.FileName, TsTypesWriter.Write(model)),
            TypesLanguage.Dart => new GeneratedTypes(language, schemaVersion, DartTypesWriter.FileName, DartTypesWriter.Write(model)),
            TypesLanguage.CSharp => new GeneratedTypes(language, schemaVersion, CsTypesWriter.FileName, CsTypesWriter.Write(model)),
            _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Not a types language."),
        };
    }
}
