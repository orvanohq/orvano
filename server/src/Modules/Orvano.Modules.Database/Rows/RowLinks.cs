using System.Text.Json;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Rows;

/// <summary>
/// Turns each answered file column into its link object (spec 0051, AC-5): <c>{"id", "url", "expires_at"}</c>, decided
/// by Storage for the reading caller through <see cref="IFileReferences.LinkAsync"/>, one call per bucket per answer,
/// relation expansions included. Only answers are decorated; events, cursors and audit rows keep the <c>fil_</c> text.
/// </summary>
internal sealed class RowLinks(IFileReferences files)
{
    // A key no bucket name can have, for columns with no bucket (made before spec 0051).
    private const string NoBucket = "\0";

    public async Task<JsonElement> DecorateAsync(RowContext context, Selection selection, JsonElement row, CancellationToken cancellationToken) =>
        (await DecorateAsync(context, selection, [row], cancellationToken).ConfigureAwait(false))[0];

    public async Task<IReadOnlyList<JsonElement>> DecorateAsync(RowContext context, Selection selection, IReadOnlyList<JsonElement> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(rows);
        var top = selection.Fields.Where(f => f.Column.Kind == ValueKind.File)
            .GroupBy(f => f.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => BucketKey(g.First().Column), StringComparer.Ordinal);
        var nested = selection.Expansions
            .Select(e => (e.Key, Fields: e.Fields.Where(c => c.Kind == ValueKind.File).ToDictionary(c => c.Name, BucketKey, StringComparer.Ordinal)))
            .Where(e => e.Fields.Count > 0)
            .GroupBy(e => e.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Fields, StringComparer.Ordinal);
        if (top.Count == 0 && nested.Count == 0 || rows.Count == 0)
        {
            return rows;
        }

        var wanted = new Dictionary<string, HashSet<FileId>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            Collect(row, top, wanted);
            foreach (var (key, fields) in nested)
            {
                if (row.TryGetProperty(key, out var expanded) && expanded.ValueKind == JsonValueKind.Object)
                {
                    Collect(expanded, fields, wanted);
                }
            }
        }

        if (wanted.Count == 0)
        {
            return rows;
        }

        var caller = context.Caller.ToRulesCaller();
        var links = new Dictionary<string, IReadOnlyDictionary<FileId, FileLink>>(StringComparer.Ordinal);
        foreach (var (bucket, ids) in wanted.OrderBy(w => w.Key, StringComparer.Ordinal))
        {
            links[bucket] = await files.LinkAsync(context.Project, caller, bucket == NoBucket ? null : bucket, ids, cancellationToken).ConfigureAwait(false);
        }

        return [.. rows.Select(row => RowSql.Json(writer => Rewrite(writer, row, top, nested, links)))];
    }

    private static string BucketKey(RowColumn column) => column.Model.Bucket ?? NoBucket;

    private static void Collect(JsonElement row, Dictionary<string, string> fields, Dictionary<string, HashSet<FileId>> wanted)
    {
        foreach (var (key, bucket) in fields)
        {
            if (row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && OrvanoId.TryParse<FileId>(value.GetString(), out var id, out _))
            {
                if (!wanted.TryGetValue(bucket, out var set))
                {
                    wanted[bucket] = set = [];
                }

                set.Add(id);
            }
        }
    }

    private static void Rewrite(Utf8JsonWriter writer, JsonElement row, Dictionary<string, string> fields, Dictionary<string, Dictionary<string, string>>? nested,
        Dictionary<string, IReadOnlyDictionary<FileId, FileLink>> links)
    {
        writer.WriteStartObject();
        foreach (var property in row.EnumerateObject())
        {
            if (fields.TryGetValue(property.Name, out var bucket) && property.Value.ValueKind == JsonValueKind.String
                && OrvanoId.TryParse<FileId>(property.Value.GetString(), out var id, out _))
            {
                writer.WritePropertyName(property.Name);
                var link = links.TryGetValue(bucket, out var found) && found.TryGetValue(id, out var made) ? made : new FileLink(id, null, null);
                WriteLink(writer, link);
            }
            else if (nested is not null && nested.TryGetValue(property.Name, out var inner) && property.Value.ValueKind == JsonValueKind.Object)
            {
                writer.WritePropertyName(property.Name);
                Rewrite(writer, property.Value, inner, null, links);
            }
            else
            {
                property.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteLink(Utf8JsonWriter writer, FileLink link)
    {
        writer.WriteStartObject();
        writer.WriteString("id", link.Id.ToString());
        if (link.Url is { } url)
        {
            writer.WriteString("url", url);
        }
        else
        {
            writer.WriteNull("url");
        }

        if (link.ExpiresAt is { } expires)
        {
            writer.WriteString("expires_at", RowValues.FormatTime(expires));
        }
        else
        {
            writer.WriteNull("expires_at");
        }

        writer.WriteEndObject();
    }
}
