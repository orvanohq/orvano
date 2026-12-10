using System.Text.RegularExpressions;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Rooms;

/// <summary>
/// A room (spec 0044, AC-1): 1 to 8 segments matching <c>^[A-Za-z0-9_-]{1,64}$</c> joined by <c>.</c>, at most 128
/// characters, compared case sensitively. A room rule's prefix uses the same grammar, or is <c>*</c>.
/// </summary>
internal sealed partial class RoomName
{
    /// <summary>The most segments in a room.</summary>
    public const int MaxSegments = 8;

    /// <summary>The prefix that covers every room.</summary>
    public const string Any = "*";

    private RoomName(string text, string[] segments)
    {
        Text = text;
        Segments = segments;
    }

    /// <summary>The room as sent.</summary>
    public string Text { get; }

    /// <summary>Its segments.</summary>
    public IReadOnlyList<string> Segments { get; }

    /// <summary>Parses a room, or answers <see langword="null"/> when it breaks the grammar.</summary>
    public static RoomName? TryParse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > RealtimeProtocol.MaxRoomLength)
        {
            return null;
        }

        var segments = text.Split('.');
        if (segments.Length > MaxSegments)
        {
            return null;
        }

        foreach (var segment in segments)
        {
            if (!Segment().IsMatch(segment))
            {
                return null;
            }
        }

        return new RoomName(text, segments);
    }

    /// <summary>Whether <paramref name="prefix"/> is a valid room rule prefix: <c>*</c> or a room.</summary>
    public static bool IsPrefix(string? prefix) => prefix == Any || TryParse(prefix) is not null;

    public override string ToString() => Text;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();
}
