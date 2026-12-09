using System.Text.Json;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Rows;

/// <summary>One row a request writes: the columns it sent with their parsed values, in body order, and the owner to set.</summary>
/// <param name="Values">The sent columns (never <c>id</c>, <c>created_at</c> or <c>updated_at</c>; <c>owner_id</c> only from a bypass caller).</param>
/// <param name="OwnerSent">Whether the body held <c>owner_id</c> (a bypass caller only).</param>
internal sealed record RowInput(IReadOnlyList<(RowColumn Column, object? Value)> Values, bool OwnerSent)
{
    /// <summary>The sent column names, sorted (an update's <c>changed</c>, a create's audit <c>columns</c>).</summary>
    public IReadOnlyList<string> SortedKeys => [.. Values.Select(v => v.Column.Name).Order(StringComparer.Ordinal)];

    public object? ValueOf(RowColumn column) => Values.FirstOrDefault(v => v.Column == column).Value;

    public bool Holds(RowColumn column) => Values.Any(v => v.Column == column);
}

/// <summary>
/// Walks a JSON body against a table's columns (spec 0032, AC-3 to AC-5 and AC-8): exact keys, unknown fields with a
/// hint, read only columns, <c>owner_id</c> by access, required columns and each value's type. Every failure is
/// collected (up to 100), so one answer lists them all.
/// </summary>
internal static class RowBody
{
    public const int MaxErrors = 100;
    public const int MaxBulkRows = 1_000;

    // A json value may nest 64 levels inside a bulk body's object, array and row object.
    private static readonly JsonDocumentOptions Options = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = RowValues.MaxJsonDepth + 4,
    };

    /// <summary>Parses the body. Throws <c>request.invalid</c> for an empty body, bad JSON or a repeated key.</summary>
    public static JsonDocument Parse(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty)
        {
            throw new ApiException(PlatformErrors.RequestInvalid, "A JSON body is required.");
        }

        try
        {
            return JsonDocument.Parse(body, Options);
        }
        catch (JsonException exception)
        {
            var duplicate = exception.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase);
            throw new ApiException(PlatformErrors.RequestInvalid, duplicate
                ? "The body names one field twice."
                : $"The body is not valid JSON, or nests deeper than {RowValues.MaxJsonDepth} levels (line {(exception.LineNumber ?? 0) + 1}, position {(exception.BytePositionInLine ?? 0) + 1}).");
        }
    }

    /// <summary>The rows of a single create or an update: the body is one object.</summary>
    public static RowInput One(RowTable table, JsonElement body, bool create, bool bypass)
    {
        var walk = new Walk(table, bypass);
        var input = walk.Row(body, "", "body", create);
        walk.ThrowIfAny();
        if (!create && input!.Values.Count == 0)
        {
            throw RowErrors.Validation([new FieldError("body", "body", "required", "Send at least one column to change.")]);
        }

        return input!;
    }

    /// <summary>The rows of a bulk insert: <c>{ "rows": [ ... ] }</c> with 1 to 1,000 objects.</summary>
    public static IReadOnlyList<RowInput> Many(RowTable table, JsonElement body, bool bypass)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw RowErrors.Validation([new FieldError("body", "body", "invalid_type", "The body is an object: { \"rows\": [ ... ] }.")]);
        }

        JsonElement? rows = null;
        foreach (var property in body.EnumerateObject())
        {
            if (property.Name != "rows")
            {
                throw new ApiException(PlatformErrors.RequestUnknownField, $"The field '{Shorten(property.Name)}' is not known.", "A bulk insert body holds only rows.",
                    [new FieldError("body", property.Name, "unknown_field", "This field is not known.")]);
            }

            rows = property.Value;
        }

        if (rows is not { } list)
        {
            throw RowErrors.Validation([new FieldError("body", "rows", "required", "This field is required.")]);
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            throw RowErrors.Validation([new FieldError("body", "rows", "invalid_type", "rows is an array of row objects.")]);
        }

        var count = list.GetArrayLength();
        if (count is 0 or > MaxBulkRows)
        {
            throw RowErrors.Validation([new FieldError("body", "rows", count == 0 ? "too_short" : "too_long", $"rows holds 1 to {MaxBulkRows} rows.")]);
        }

        var walk = new Walk(table, bypass);
        var inputs = new List<RowInput>(count);
        var index = 0;
        foreach (var row in list.EnumerateArray())
        {
            var path = $"rows[{index}]";
            if (walk.Row(row, path + ".", path, create: true) is { } input)
            {
                inputs.Add(input);
            }

            index++;
        }

        walk.ThrowIfAny();
        return inputs;
    }

    private static string Shorten(string text) => text.Length <= 80 ? text : text[..80] + "…";

    private sealed class Walk(RowTable table, bool bypass)
    {
        private readonly List<FieldError> _errors = [];
        private readonly List<FieldError> _unknown = [];
        private string? _hint;

        public RowInput? Row(JsonElement row, string prefix, string self, bool create)
        {
            if (row.ValueKind != JsonValueKind.Object)
            {
                Add(new FieldError("body", self, "invalid_type", "A row is a JSON object of column names and values."));
                return null;
            }

            var values = new List<(RowColumn, object?)>();
            var ownerSent = false;
            foreach (var property in row.EnumerateObject())
            {
                var path = prefix + property.Name;
                if (table.Find(property.Name) is not { } column)
                {
                    if (_unknown.Count < MaxErrors)
                    {
                        _unknown.Add(new FieldError("body", path, "unknown_field", "This field is not a column of the table."));
                    }

                    _hint ??= table.HintFor(property.Name);
                    continue;
                }

                if (column.IsReadOnly || (column.IsOwner && !bypass))
                {
                    Add(new FieldError("body", path, "read_only", column.IsOwner
                        ? "owner_id is set by Orvano to the caller under the table's rules; leave it out."
                        : $"{column.Name} is set by Orvano; leave it out."));
                    continue;
                }

                if (property.Value.ValueKind == JsonValueKind.Null && column.Required)
                {
                    Add(new FieldError("body", path, "required", $"{column.Name} is required, so it cannot be null."));
                    continue;
                }

                if (!RowValues.TryFromJson(column, property.Value, out var value, out var code, out var detail))
                {
                    Add(new FieldError("body", path, code, detail));
                    continue;
                }

                if (column.IsOwner)
                {
                    ownerSent = true;
                }

                values.Add((column, value));
            }

            if (create)
            {
                foreach (var column in table.Columns.Where(c => !c.Model.System && c.Required && c.Model.Default is null))
                {
                    if (!row.TryGetProperty(column.Name, out _))
                    {
                        Add(new FieldError("body", prefix + column.Name, "required", $"{column.Name} is required and has no default."));
                    }
                }
            }

            return new RowInput(values, ownerSent);
        }

        public void ThrowIfAny()
        {
            if (_unknown.Count > 0)
            {
                throw new ApiException(PlatformErrors.RequestUnknownField,
                    _unknown.Count == 1 ? $"The field '{Shorten(_unknown[0].Field)}' is not known." : $"The field '{Shorten(_unknown[0].Field)}' and {_unknown.Count - 1} more are not known.",
                    _hint, _unknown);
            }

            if (_errors.Count > 0)
            {
                throw RowErrors.Validation(_errors);
            }
        }

        private void Add(FieldError error)
        {
            if (_errors.Count < MaxErrors)
            {
                _errors.Add(error);
            }
        }
    }
}
