using System.Buffers.Text;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;
using Orvano.Wire.Json;
using Orvano.Wire.Paging;

namespace Orvano.Infrastructure.Api.Paging;

/// <summary>
/// The paging part of a list request (spec 0006, "Pagination"): <c>limit</c> and the decoded <c>cursor</c>. Declare
/// it as a handler parameter. Fetch <see cref="Limit"/> plus one rows with a keyset condition on <see cref="After"/>
/// (never <c>OFFSET</c>), ordered by a total order that ends with <c>id</c>, then call <see cref="ToPage{T}"/>.
/// </summary>
public sealed class PageRequest
{
    /// <summary>The page size when <c>limit</c> is left out.</summary>
    public const int DefaultLimit = 50;

    /// <summary>The largest <c>limit</c>.</summary>
    public const int MaxLimit = 200;

    /// <summary>The longest cursor a list takes unless its endpoint says otherwise with <c>WithCursorLimit</c>.</summary>
    public const int DefaultMaxCursorLength = 1024;

    private PageRequest(int limit, JsonElement[]? after, string fingerprint)
    {
        Limit = limit;
        After = after;
        Fingerprint = fingerprint;
    }

    /// <summary>How many rows the page holds at most.</summary>
    public int Limit { get; }

    /// <summary>The sort keys of the last row of the previous page, or null on the first page.</summary>
    public IReadOnlyList<JsonElement>? After { get; }

    internal string Fingerprint { get; }

    /// <summary>Binds from the query string. Throws <see cref="ApiException"/> for a bad <c>limit</c> or <c>cursor</c>.</summary>
    public static ValueTask<PageRequest?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        ArgumentNullException.ThrowIfNull(context);
        var query = context.Request.Query;

        var limit = DefaultLimit;
        if (query.TryGetValue("limit", out var limits))
        {
            if (limits.Count != 1 || !IsDigits(limits[0]) || !int.TryParse(limits[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > MaxLimit)
            {
                throw new ApiException(PlatformErrors.PaginationLimitInvalid, $"limit must be a whole number from 1 to {MaxLimit}.");
            }
        }

        var fingerprint = FingerprintOf(context.Request);
        JsonElement[]? after = null;
        if (query.TryGetValue("cursor", out var cursors))
        {
            var maxLength = context.GetEndpoint()?.Metadata.GetMetadata<CursorLimitMetadata>()?.MaxLength ?? DefaultMaxCursorLength;
            after = (cursors.Count == 1 ? Cursor.Decode(cursors[0], fingerprint, maxLength) : null) ?? throw InvalidCursor();
        }

        return ValueTask.FromResult<PageRequest?>(new PageRequest(limit, after, fingerprint));
    }

    /// <summary>
    /// The decoded keys, after checking there are exactly <paramref name="count"/> of them. Throws
    /// <c>pagination.cursor_invalid</c> otherwise. Null on the first page.
    /// </summary>
    public IReadOnlyList<JsonElement>? AfterKeys(int count)
    {
        if (After is not null && After.Count != count)
        {
            throw InvalidCursor();
        }

        return After;
    }

    /// <summary>
    /// Builds the page from <see cref="Limit"/> plus one fetched rows: drops the extra row and encodes the last kept
    /// row's sort keys (strings, numbers, booleans, nulls, IDs or timestamps) as <c>next_cursor</c>, or null on the last page.
    /// </summary>
    public Page<T> ToPage<T>(IReadOnlyList<T> rows, Func<T, object?[]> keys)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(keys);
        if (rows.Count <= Limit)
        {
            return new Page<T>(rows, null);
        }

        var kept = rows.Take(Limit).ToList();
        return new Page<T>(kept, Cursor.Encode(Fingerprint, keys(kept[^1])));
    }

    /// <summary>The <c>pagination.cursor_invalid</c> problem, for a handler that refuses the keys it got.</summary>
    public static ApiException InvalidCursor() =>
        new(PlatformErrors.PaginationCursorInvalid, "The cursor does not belong to this list query.");

    private static bool IsDigits(string? text) => !string.IsNullOrEmpty(text) && text.All(char.IsAsciiDigit);

    internal static string FingerprintOf(HttpRequest request)
    {
        var pairs = request.Query
            .Where(pair => !pair.Key.Equals("limit", StringComparison.OrdinalIgnoreCase) && !pair.Key.Equals("cursor", StringComparison.OrdinalIgnoreCase))
            .SelectMany(pair => pair.Value.Select(value => (pair.Key, Value: value ?? "")))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ThenBy(pair => pair.Value, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={pair.Value}");
        var text = (request.PathBase + request.Path).Value + "\n" + string.Join('&', pairs);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }
}

/// <summary>
/// The cursor format: base64url (no padding) of <c>{"v":1,"f":"&lt;fingerprint&gt;","k":[...]}</c>. Opaque and not
/// signed; the fingerprint ties it to its query.
/// </summary>
/// <summary>The longest cursor an endpoint's list takes, set with <see cref="CursorLimits.WithCursorLimit{TBuilder}"/>.</summary>
/// <param name="MaxLength">The longest cursor in characters.</param>
public sealed record CursorLimitMetadata(int MaxLength);

/// <summary>Sets a list endpoint's longest cursor (spec 0032: rows page by up to 8 KiB of sort keys).</summary>
public static class CursorLimits
{
    /// <summary>Lets the endpoint's <see cref="PageRequest"/> take cursors up to <paramref name="maxLength"/> characters.</summary>
    public static TBuilder WithCursorLimit<TBuilder>(this TBuilder builder, int maxLength)
        where TBuilder : Microsoft.AspNetCore.Builder.IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, PageRequest.DefaultMaxCursorLength);
        return Microsoft.AspNetCore.Builder.RoutingEndpointConventionBuilderExtensions.WithMetadata(builder, new CursorLimitMetadata(maxLength));
    }
}

internal static class Cursor
{
    // base64url needs no HTML escaping, and "'" as "\u0027" would make a long key six times longer, past a request line.
    private static readonly JsonWriterOptions Writing = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Encode(string fingerprint, object?[] keys)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, Writing))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 1);
            writer.WriteString("f", fingerprint);
            writer.WriteStartArray("k");
            foreach (var key in keys)
            {
                switch (key)
                {
                    case string text:
                        writer.WriteStringValue(text);
                        break;
                    case int or long or short or byte:
                        writer.WriteNumberValue(Convert.ToInt64(key, CultureInfo.InvariantCulture));
                        break;
                    case bool flag:
                        writer.WriteBooleanValue(flag);
                        break;
                    case decimal or double or float:
                        writer.WriteNumberValue(Convert.ToDecimal(key, CultureInfo.InvariantCulture));
                        break;
                    case DateTimeOffset time:
                        writer.WriteStringValue(time.ToUniversalTime().ToString(UtcTimestampConverter.Format, CultureInfo.InvariantCulture));
                        break;
                    case null:
                        writer.WriteNullValue();
                        break;
                    default:
                        writer.WriteStringValue(key.ToString());
                        break;
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Base64Url.EncodeToString(buffer.ToArray());
    }

    // Null for anything that does not decode or belongs to another query.
    public static JsonElement[]? Decode(string? text, string fingerprint, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length > maxLength || !Base64Url.IsValid(text))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(text));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != 1
                || !root.TryGetProperty("f", out var found) || found.ValueKind != JsonValueKind.String || found.GetString() != fingerprint
                || !root.TryGetProperty("k", out var keys) || keys.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var values = keys.EnumerateArray().Select(key => key.Clone()).ToArray();
            return values.All(key => key.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)
                ? values
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
