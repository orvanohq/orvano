using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Infrastructure.Api.Contract;

namespace Orvano.Modules.Database.Rows;

/// <summary>
/// One row of a project's table on the wire (spec 0032, AC-3): a JSON object of column names (or expansion keys) and
/// values. Free form in the contract; typed by feature 37.
/// </summary>
[FreeFormObject]
[JsonConverter(typeof(DbRowConverter))]
internal sealed class DbRow(JsonElement value)
{
    /// <summary>The row's JSON object.</summary>
    public JsonElement Value { get; } = value;
}

/// <summary>Writes a <see cref="DbRow"/> as its JSON object, and reads any JSON object into one.</summary>
internal sealed class DbRowConverter : JsonConverter<DbRow>
{
    public override DbRow Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = JsonElement.ParseValue(ref reader);
        return value.ValueKind == JsonValueKind.Object ? new DbRow(value) : throw new JsonException("A row is a JSON object.");
    }

    public override void Write(Utf8JsonWriter writer, DbRow value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        value.Value.WriteTo(writer);
    }
}

/// <summary>The body of a bulk insert: 1 to 1,000 rows, inserted in one transaction or not at all.</summary>
/// <param name="Rows">The rows to create; each may hold different columns.</param>
internal sealed record DbRowBulkInsert(IReadOnlyList<DbRow> Rows);

/// <summary>The answer of a bulk insert: each new row in input order, shaped by <c>select</c>, or only its ID when the caller may not read it.</summary>
/// <param name="Data">The new rows.</param>
internal sealed record DbRowBulkResult(IReadOnlyList<DbRow> Data);

/// <summary>The number of rows matching a filter that the caller may read.</summary>
/// <param name="Count">The count.</param>
internal sealed record DbRowCount(long Count);
