using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Logs.Search;

/// <summary>Where a page of <c>log.list</c> stopped, and the range every later page reads.</summary>
/// <param name="At">The last entry's time, in microseconds since the Unix epoch.</param>
/// <param name="Seq">The last entry's sequence number.</param>
/// <param name="Since">The resolved start of the range, in microseconds.</param>
/// <param name="Until">The resolved end of the range, in microseconds.</param>
internal readonly record struct LogPlace(long At, long Seq, long Since, long Until);

/// <summary>
/// The keys <c>log.list</c> puts in its page cursor (spec 0065, AC-6): the last entry's <c>(at, seq)</c>, the resolved
/// <c>since</c> and <c>until</c>, and a tag, an <see cref="IKeyedHash"/> over those and the binding (the project and the
/// caller). The page cursor's own fingerprint already ties it to the request's filters and order, so a cursor reused
/// with other filters, by another caller or in another project, or changed in any way answers <c>pagination.cursor_invalid</c>.
/// </summary>
internal static class LogCursor
{
    public const string TagPurpose = "logs.cursor";

    private const int TagBytes = 16;

    /// <summary>The keys of the page's last row.</summary>
    public static object?[] Keys(IKeyedHash hash, ProjectId project, Actor actor, LogPlace place)
    {
        ArgumentNullException.ThrowIfNull(hash);
        return [place.At, place.Seq, place.Since, place.Until, Tag(hash, project, actor, place)];
    }

    /// <summary>The place a page request's keys name; throws <c>pagination.cursor_invalid</c> for anything else. Null on the first page.</summary>
    public static LogPlace? Read(IKeyedHash hash, ProjectId project, Actor actor, PageRequest page)
    {
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentNullException.ThrowIfNull(page);
        if (page.AfterKeys(5) is not { } keys)
        {
            return null;
        }

        if (!Long(keys[0], out var at) || !Long(keys[1], out var seq) || !Long(keys[2], out var since) || !Long(keys[3], out var until)
            || keys[4].ValueKind != JsonValueKind.String || keys[4].GetString() is not { } tag)
        {
            throw PageRequest.InvalidCursor();
        }

        var place = new LogPlace(at, seq, since, until);
        var expected = Encoding.ASCII.GetBytes(Tag(hash, project, actor, place));
        if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(tag)))
        {
            throw PageRequest.InvalidCursor();
        }

        return place;
    }

    /// <summary>Microseconds since the Unix epoch, Postgres's precision.</summary>
    public static long Micros(DateTimeOffset time) => (time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;

    public static DateTimeOffset FromMicros(long micros) => new(DateTimeOffset.UnixEpoch.UtcTicks + (micros * 10), TimeSpan.Zero);

    private static bool Long(JsonElement element, out long value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value) && value >= 0;
    }

    private static string Tag(IKeyedHash hash, ProjectId project, Actor actor, LogPlace place)
    {
        var caller = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{actor.Type.ToName()}:{actor.Id:N}"));
        var data = new byte[16 + 32 + caller.Length];
        project.Value.TryWriteBytes(data.AsSpan(0, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(16), place.At);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(24), place.Seq);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(32), place.Since);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(40), place.Until);
        caller.CopyTo(data.AsSpan(48));
        return Base64Url.EncodeToString(hash.Compute(TagPurpose, data).AsSpan(0, TagBytes));
    }
}
