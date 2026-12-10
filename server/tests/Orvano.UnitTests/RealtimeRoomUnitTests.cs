using System.Text.Json;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Realtime.Rooms;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>Spec 0044: the room grammar, rule matching and the default, without a socket.</summary>
public sealed class RealtimeRoomUnitTests
{
    private static readonly Guid A = Guid.Parse("0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b");
    private static readonly Guid B = Guid.Parse("0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7c");

    private static PermissionCaller User(Guid id, params string[] labels) => new(CallerKind.User, id, labels, Bypass: false);

    private static RoomName Room(string text) => RoomName.TryParse(text) ?? throw new ArgumentException(text);

    // covers: AC-1
    [Theory]
    [InlineData("lobby", true)]
    [InlineData("doc.1", true)]
    [InlineData("a-b_c.D9", true)]
    [InlineData("a.b.c.d.e.f.g.h", true)]
    [InlineData("a.b.c.d.e.f.g.h.i", false)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("a..b", false)]
    [InlineData("a.", false)]
    [InlineData("a b", false)]
    [InlineData("é", false)]
    [InlineData("*", false)]
    public void A_room_is_one_to_eight_segments(string text, bool ok) => Assert.Equal(ok, RoomName.TryParse(text) is not null);

    // covers: AC-1
    [Fact]
    public void A_room_is_at_most_128_characters_and_a_segment_at_most_64()
    {
        var segment64 = new string('a', 64);
        Assert.NotNull(RoomName.TryParse(segment64));
        Assert.Null(RoomName.TryParse(segment64 + "a"));
        Assert.NotNull(RoomName.TryParse(segment64 + "." + new string('b', 63)));
        Assert.Null(RoomName.TryParse(segment64 + "." + new string('b', 64)));
    }

    // covers: AC-8
    [Theory]
    [InlineData("*", true)]
    [InlineData("chat", true)]
    [InlineData("chat.team", true)]
    [InlineData("chat.*", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_prefix_is_star_or_a_room(string? text, bool ok) => Assert.Equal(ok, RoomName.IsPrefix(text));

    // covers: AC-11
    [Fact]
    public void With_no_rule_signed_in_users_join_and_send_and_guests_and_plain_agents_do_not()
    {
        var rules = RoomRuleSet.From([], epoch: 0);
        var lobby = Room("lobby");
        Assert.True(rules.CanJoin(User(A), lobby));
        Assert.True(rules.CanSend(User(A), lobby));
        Assert.False(rules.CanJoin(PermissionCaller.Guest, lobby));
        var agent = new PermissionCaller(CallerKind.Agent, null, [], Bypass: false);
        Assert.False(rules.CanJoin(agent, lobby));
        var key = new PermissionCaller(CallerKind.ApiKey, null, [], Bypass: true);
        Assert.True(rules.CanJoin(key, lobby));
        Assert.True(rules.CanSend(key, lobby));
    }

    // covers: AC-2, AC-11
    [Fact]
    public void The_longest_whole_segment_prefix_wins_then_star_then_the_default()
    {
        var rules = RoomRuleSet.From(
        [
            new StoredRoomRule("*", ["guests"], ["guests"]),
            new StoredRoomRule("game", ["label:player"], ["label:player"]),
            new StoredRoomRule("game.open", ["any"], ["users"]),
        ], epoch: 1);

        Assert.Equal("game.open", rules.RuleFor(Room("game.open.t1")).Prefix);
        Assert.Equal("game.open", rules.RuleFor(Room("game.open")).Prefix);
        Assert.Equal("game", rules.RuleFor(Room("game.closed")).Prefix);
        Assert.Equal("*", rules.RuleFor(Room("gameX")).Prefix);
        Assert.Equal("*", rules.RuleFor(Room("Game")).Prefix);
        Assert.True(rules.CanJoin(PermissionCaller.Guest, Room("game.open.t1")));
        Assert.False(rules.CanSend(PermissionCaller.Guest, Room("game.open.t1")));
        Assert.False(rules.CanJoin(User(A), Room("game.x")));
        Assert.True(rules.CanJoin(User(A, "player"), Room("game.x")));
        Assert.Equal("", RoomRuleSet.From([], 0).RuleFor(Room("x")).Prefix);
    }

    // covers: AC-11
    [Fact]
    public void Owner_matches_the_user_whose_id_is_a_segment()
    {
        var rules = RoomRuleSet.From([new StoredRoomRule("inbox", ["owner"], ["owner", $"user:{UserId.From(B)}"])], epoch: 0);
        var inboxA = Room($"inbox.{UserId.From(A)}");
        Assert.True(rules.CanJoin(User(A), inboxA));
        Assert.False(rules.CanJoin(User(B), inboxA));
        Assert.True(rules.CanSend(User(B), inboxA));
        Assert.False(rules.CanJoin(PermissionCaller.Guest, inboxA));
    }

    // covers: AC-10
    [Fact]
    public void A_stored_list_that_does_not_parse_refuses_everyone_under_rules()
    {
        var rules = RoomRuleSet.From([new StoredRoomRule("chat", ["nonsense:"], ["users"])], epoch: 0);
        Assert.Equal(["chat"], rules.Unparsable);
        Assert.False(rules.CanJoin(User(A), Room("chat")));
        Assert.True(rules.CanJoin(new PermissionCaller(CallerKind.ApiKey, null, [], Bypass: true), Room("chat")));
    }

    // covers: AC-6
    [Fact]
    public void The_frame_budget_refills_over_time_and_refuses_a_send_whole()
    {
        var clock = new ManualTime();
        var state = new RoomState();
        Assert.True(state.TryTakeFrames(80, 100, clock));
        Assert.False(state.TryTakeFrames(30, 100, clock));
        Assert.True(state.TryTakeFrames(20, 100, clock));
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(state.TryTakeFrames(50, 100, clock));
        Assert.False(state.TryTakeFrames(1, 100, clock));
    }

    // covers: AC-3, AC-5
    [Fact]
    public void Frames_carry_self_only_to_the_member_and_relay_the_payload_as_received()
    {
        var tail = RoomFrames.BroadcastTail("doc.1", "cursor", "{\"x\":  5}"u8.ToArray(), "user", UserId.From(A));
        using var broadcast = JsonDocument.Parse(RoomFrames.Broadcast("s1", tail));
        var root = broadcast.RootElement;
        Assert.Equal("broadcast", root.GetProperty("type").GetString());
        Assert.Equal("s1", root.GetProperty("id").GetString());
        Assert.Equal("doc.1", root.GetProperty("room").GetString());
        Assert.Equal("{\"x\":  5}", root.GetProperty("payload").GetRawText());
        Assert.Equal(UserId.From(A).ToString(), root.GetProperty("from").GetProperty("user_id").GetString());
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks = 1_000_000;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
