using System.Text.Json.Nodes;

namespace Orvano.Sdk;

/// <summary>
/// A <c>file</c> column's value as a row answers it (spec 0051): the file's <c>fil_</c> ID, a link that works with no
/// credential, and when that link expires. <see cref="Url"/> is null when the file is gone or the reader may not read
/// it; the row still answers <see cref="Id"/>. Write the column back with <see cref="Id"/>.
/// </summary>
/// <param name="Id">The file's ID (<c>fil_…</c>): what a write sends.</param>
/// <param name="Url">A link to the file that needs no credential, or null.</param>
/// <param name="ExpiresAt">When <paramref name="Url"/> stops working, in UTC; null for a public bucket's link or no link.</param>
public sealed record OrvanoFileLink(string Id, string? Url = null, DateTimeOffset? ExpiresAt = null)
{
    /// <summary>Reads <c>{"id", "url", "expires_at"}</c> as the API answers it. Throws <see cref="FormatException"/> for any other shape.</summary>
    /// <param name="json">The column's value.</param>
    public static OrvanoFileLink FromJson(JsonObject json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var id = RowJson.TextOf(json["id"]) ?? throw new FormatException("A file link needs id as a string.");
        var urlNode = json["url"];
        var url = urlNode is null ? null : RowJson.TextOf(urlNode) ?? throw new FormatException("A file link needs url as a string or null.");
        var expiresNode = json["expires_at"];
        DateTimeOffset? expires = null;
        if (expiresNode is not null)
        {
            expires = RowJson.ParseDateTime(RowJson.TextOf(expiresNode))
                ?? throw new FormatException("A file link needs expires_at as a date and time or null.");
        }

        return new OrvanoFileLink(id, url, expires);
    }

    /// <summary>The value as the API answers it.</summary>
    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["url"] = Url,
        ["expires_at"] = ExpiresAt is { } at ? RowJson.EncodeDateTime(at) : null,
    };

    /// <summary>Names the file only: the link is a bearer link and stays out of logs.</summary>
    public override string ToString() => $"OrvanoFileLink({Id})";
}

/// <summary>
/// A create the caller may not read (spec 0036): the row was created, but the server answered only <c>{id}</c>. Use
/// <see cref="Ids"/>, or <c>InsertIdAsync</c> on a table you may create in but not read.
/// </summary>
public sealed class OrvanoRowHiddenException : OrvanoException
{
    internal OrvanoRowHiddenException(IReadOnlyList<string> ids, IReadOnlyList<JsonObject> results)
        : base($"Created {ids.Count} row(s) the caller may not read; the answer holds only their IDs.")
    {
        Ids = ids;
        Results = results;
    }

    /// <summary>Every new row's ID, in input order.</summary>
    public IReadOnlyList<string> Ids { get; }

    /// <summary>Each answered row: the full row when readable, <c>{id}</c> when hidden, in input order.</summary>
    public IReadOnlyList<JsonObject> Results { get; }
}
