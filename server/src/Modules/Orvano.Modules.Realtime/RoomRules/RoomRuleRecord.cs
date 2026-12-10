using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.RoomRules;

/// <summary>
/// A room rule row (spec 0044, "Data model"): who may join and who may send in the rooms under one prefix of one
/// project. The prefix is the key and never changes; both lists are stored normalized.
/// </summary>
internal sealed class RoomRuleRecord
{
    private RoomRuleRecord()
    {
    }

    public ProjectId ProjectId { get; private set; }

    public string Prefix { get; private set; } = "";

    public string[] Join { get; private set; } = [];

    public string[] Send { get; private set; } = [];

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A new rule from values already checked and normalized.</summary>
    public static RoomRuleRecord Create(ProjectId projectId, string prefix, string[] join, string[] send, DateTimeOffset now) =>
        new() { ProjectId = projectId, Prefix = prefix, Join = join, Send = send, CreatedAt = now, UpdatedAt = now };

    /// <summary>Applies the given lists (each already normalized) and answers whether anything changed.</summary>
    public bool Change(string[]? join, string[]? send, DateTimeOffset now)
    {
        var changed = false;
        if (join is not null && !join.SequenceEqual(Join, StringComparer.Ordinal))
        {
            Join = join;
            changed = true;
        }

        if (send is not null && !send.SequenceEqual(Send, StringComparer.Ordinal))
        {
            Send = send;
            changed = true;
        }

        if (changed)
        {
            UpdatedAt = now;
        }

        return changed;
    }

    /// <summary>The fields an audit diff shows.</summary>
    public IReadOnlyList<(string Name, object? Value)> Fields() => [("prefix", Prefix), ("join", Join), ("send", Send)];
}
