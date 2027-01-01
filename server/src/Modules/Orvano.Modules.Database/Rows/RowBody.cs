using System.Text.Json;
using System.Text.Unicode;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;
using Orvano.Wire.Json;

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

    // A json value may nest MaxJsonDepth levels inside a bulk body's object, array and row object.
    private static readonly JsonDocumentOptions Options = WithDepth(RowValues.MaxJsonDepth + 4);

    /// <summary>The strict parse options with room for <paramref name="depth"/> levels.</summary>
    public static JsonDocumentOptions WithDepth(int depth) => new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = depth,
    };

    /// <summary>
    /// Parses the body. Throws <c>request.invalid</c> for an empty body, bad JSON, a repeated key or text that cannot be read,
    /// and <c>request.validation_failed</c> when its numbers, written out, take too much (<see cref="JsonText.WrittenFits"/>).
    /// </summary>
    /// <param name="body">The body as sent.</param>
    /// <param name="maxBytes">The limit the body passed.</param>
    public static JsonDocument Parse(ReadOnlyMemory<byte> body, long maxBytes) => Parse(body, maxBytes, Options);

    /// <summary>Parses the body with the given options (a server transaction nests rows deeper, spec 0038).</summary>
    public static JsonDocument Parse(ReadOnlyMemory<byte> body, long maxBytes, JsonDocumentOptions options)
    {
        if (body.IsEmpty)
        {
            throw new ApiException(PlatformErrors.RequestInvalid, "A JSON body is required.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, options);
        }
        catch (JsonException exception)
        {
            var duplicate = exception.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase);
            throw new ApiException(PlatformErrors.RequestInvalid, duplicate
                ? "The body names one field twice."
                : $"The body is not valid JSON, or a json value in it nests deeper than {RowValues.MaxJsonDepth} levels (line {(exception.LineNumber ?? 0) + 1}, position {(exception.BytePositionInLine ?? 0) + 1}).");
        }
        catch (InvalidOperationException)
        {
            // The repeated key check reads every name.
            throw UnreadableText();
        }

        if (!Utf8.IsValid(body.Span) || (body.Span.IndexOf("\\u"u8) >= 0 && !JsonText.IsWhole(document.RootElement)))
        {
            document.Dispose();
            throw UnreadableText();
        }

        // Once over the whole body, so many rows, columns or steps never add up past it.
        if (!JsonText.WrittenFits(document.RootElement, maxBytes))
        {
            document.Dispose();
            throw RowErrors.Validation([new FieldError("body", "body", "too_large",
                $"With every number's exponent written out, the body is at most {maxBytes * JsonText.MaxWrittenGrowth} bytes. Send fewer such numbers in one request, or strings.")]);
        }

        return document;
    }

    private static ApiException UnreadableText() =>
        new(PlatformErrors.RequestInvalid, "The body is not valid JSON: a string or a name holds half a surrogate pair or bytes that are not UTF-8.");

    /// <summary>The rows of a single create or an update: the body is one object.</summary>
    public static RowInput One(RowTable table, JsonElement body, bool create, bool bypass)
    {
        var failures = new WalkFailures();
        var input = new RowWalk(table, bypass, failures).Row(body, "", "body", create);
        failures.ThrowIfAny();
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

        var failures = new WalkFailures();
        var walk = new RowWalk(table, bypass, failures);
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

        failures.ThrowIfAny();
        return inputs;
    }

    private static string Shorten(string text) => text.Length <= 80 ? text : text[..80] + "…";
}

/// <summary>
/// Resolves a server transaction's <c>{"$ref": "name"}</c> on a relation column (spec 0038, AC-6) to the referenced
/// step's made ID, or says why it cannot.
/// </summary>
internal delegate bool RefResolver(RowColumn column, JsonElement marker, out Guid id, out string detail);

/// <summary>The failures of walking one or more row bodies, collected so one answer lists them all (up to 100 of each kind).</summary>
internal sealed class WalkFailures
{
    private readonly List<FieldError> _errors = [];
    private readonly List<FieldError> _unknown = [];

    /// <summary>The closest column for the first unknown field, as a hint.</summary>
    public string? Hint { get; private set; }

    public IReadOnlyList<FieldError> Errors => _errors;

    public IReadOnlyList<FieldError> Unknown => _unknown;

    public void Add(FieldError error)
    {
        if (_errors.Count < RowBody.MaxErrors)
        {
            _errors.Add(error);
        }
    }

    public void AddUnknown(FieldError error, string? hint)
    {
        if (_unknown.Count < RowBody.MaxErrors)
        {
            _unknown.Add(error);
        }

        Hint ??= hint;
    }

    /// <summary>Throws <c>request.unknown_field</c> for any unknown field, else <c>request.validation_failed</c> for any other failure.</summary>
    public void ThrowIfAny()
    {
        if (_unknown.Count > 0)
        {
            throw UnknownProblem(_unknown, Hint);
        }

        if (_errors.Count > 0)
        {
            throw RowErrors.Validation(_errors);
        }
    }

    /// <summary>The <c>request.unknown_field</c> problem for these entries.</summary>
    public static ApiException UnknownProblem(IReadOnlyList<FieldError> unknown, string? hint) =>
        new(PlatformErrors.RequestUnknownField,
            unknown.Count == 1 ? $"The field '{Shorten(unknown[0].Field)}' is not known." : $"The field '{Shorten(unknown[0].Field)}' and {unknown.Count - 1} more are not known.",
            hint, unknown);

    private static string Shorten(string text) => text.Length <= 80 ? text : text[..80] + "…";
}

/// <summary>
/// Walks one row object against a table's columns (spec 0032, AC-3 to AC-5): exact keys, unknown fields with a hint,
/// read only columns, <c>owner_id</c> by access, required columns and each value's type. A server transaction hands a
/// <see cref="RefResolver"/> so a relation column may hold <c>{"$ref": "name"}</c> (spec 0038, AC-6).
/// </summary>
internal sealed class RowWalk(RowTable table, bool bypass, WalkFailures failures, RefResolver? refs = null)
{
    public RowInput? Row(JsonElement row, string prefix, string self, bool create)
    {
        if (row.ValueKind != JsonValueKind.Object)
        {
            failures.Add(new FieldError("body", self, "invalid_type", "A row is a JSON object of column names and values."));
            return null;
        }

        var values = new List<(RowColumn, object?)>();
        var ownerSent = false;
        foreach (var property in row.EnumerateObject())
        {
            var path = prefix + property.Name;
            if (table.Find(property.Name) is not { } column)
            {
                failures.AddUnknown(new FieldError("body", path, "unknown_field", "This field is not a column of the table."), table.HintFor(property.Name));
                continue;
            }

            if (column.IsReadOnly || (column.IsOwner && !bypass))
            {
                failures.Add(new FieldError("body", path, "read_only", column.IsOwner
                    ? "owner_id is set by Orvano to the caller under the table's rules; leave it out."
                    : $"{column.Name} is set by Orvano; leave it out."));
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.Null && column.Required)
            {
                failures.Add(new FieldError("body", path, "required", $"{column.Name} is required, so it cannot be null."));
                continue;
            }

            if (refs is not null && column.IsRelation && property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("$ref", out _))
            {
                if (refs(column, property.Value, out var referenced, out var why))
                {
                    values.Add((column, referenced));
                }
                else
                {
                    failures.Add(new FieldError("body", path, "invalid_value", why));
                }

                continue;
            }

            if (!RowValues.TryFromJson(column, property.Value, out var value, out var code, out var detail))
            {
                failures.Add(new FieldError("body", path, code, detail));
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
                    failures.Add(new FieldError("body", prefix + column.Name, "required", $"{column.Name} is required and has no default."));
                }
            }
        }

        return new RowInput(values, ownerSent);
    }
}
