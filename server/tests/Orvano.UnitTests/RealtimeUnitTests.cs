using System.Text;
using System.Text.Json;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Modules.Realtime.Channels;
using Orvano.Modules.Realtime.Connections;
using Orvano.Modules.Realtime.Protocol;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Realtime;

namespace Orvano.UnitTests;

/// <summary>Spec 0042: channel names, filters, message reading and the control events, without a socket.</summary>
public sealed class RealtimeUnitTests
{
    [Fact]
    public void A_drop_the_client_may_resume_after_says_so() // spec 0046
    {
        foreach (var code in new[] { RealtimeCloseCodes.TooSlow, RealtimeCloseCodes.Restarting })
        {
            Assert.Contains("resume", RealtimeProtocol.CloseCodes.Single(c => c.Code == code).ClientShould, StringComparison.Ordinal);
        }

        Assert.All([RealtimeErrors.TooSlow, RealtimeErrors.Restarting], e => Assert.Contains("resume", e.DefaultHint, StringComparison.Ordinal));
    }

    private static readonly Dictionary<string, ColumnSummary> Fields = new(StringComparer.Ordinal)
    {
        ["id"] = new("id", "id", true, []),
        ["owner_id"] = new("owner_id", "owner_id", false, []),
        ["created_at"] = new("created_at", "created_at", true, []),
        ["title"] = new("title", "text", true, []),
        ["status"] = new("status", "enum", false, ["open", "closed"]),
        ["room"] = new("room", "integer", false, []),
        ["pinned"] = new("pinned", "boolean", false, []),
        ["author"] = new("author", "relation", false, []),
        ["price"] = new("price", "decimal", false, []),
        ["note"] = new("note", "text", false, []),
    };

    // covers: AC-3
    [Theory]
    [InlineData("db.default.notes", "Table", "notes")]
    [InlineData("db.shop.notes.0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b", "Row", "notes")]
    [InlineData("account", "Account", null)]
    [InlineData("storage.avatars", "Storage", null)]
    [InlineData("presence.lobby", "Presence", null)]
    [InlineData("broadcast.doc.usr_1", "Broadcast", null)]
    public void Channel_names_parse_by_their_grammar(string text, string kind, string? table)
    {
        var name = ChannelName.TryParse(text);
        Assert.NotNull(name);
        Assert.Equal(kind, name.Kind.ToString());
        Assert.Equal(table, name.Table);
        Assert.Equal(table is null ? null : text.Split('.')[1], name.Database);
    }

    // covers: AC-3
    [Theory]
    [InlineData("")]
    [InlineData("db")]
    [InlineData("db.")]
    [InlineData("db.Notes")]
    [InlineData("db.1notes")]
    [InlineData("db.notes")]
    [InlineData("db.notes.0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b")]
    [InlineData("db.default.Notes")]
    [InlineData("db.Default.notes")]
    [InlineData("db.a_database_name_of_33_letters_xyz.notes")]
    [InlineData("db.default.notes.0190A9B2-7C3D-7E4F-8A1B-2C3D4E5F6A7B")]
    [InlineData("db.default.notes.42")]
    [InlineData("db.default.notes.0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b.x")]
    [InlineData("accounts")]
    [InlineData("account.x")]
    [InlineData("storage.")]
    [InlineData("storage.Avatars")]
    [InlineData("files.x")]
    public void Anything_else_is_not_a_channel(string text) => Assert.Null(ChannelName.TryParse(text));

    // covers: AC-3
    [Fact]
    public void Channel_keys_name_the_table_row_bucket_and_user()
    {
        var row = Guid.Parse("0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b");
        Assert.Equal("shop.notes", ChannelKeys.TableKey("shop", "notes"));
        Assert.Equal("db:shop.notes", ChannelKeys.Table(ChannelKeys.TableKey("shop", "notes")));
        Assert.Equal("db:default.notes:0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b", ChannelKeys.Row(ChannelKeys.TableKey("default", "notes"), row));
        Assert.Equal("storage:avatars", ChannelKeys.Storage("avatars"));
        Assert.Equal("account:0190a9b27c3d7e4f8a1b2c3d4e5f6a7b", ChannelKeys.Account(row));
    }

    // covers: AC-5
    [Fact]
    public void A_filter_matches_only_when_every_column_equals()
    {
        var user = UserId.New();
        var author = Guid.NewGuid();
        var filter = Read($$"""{"room": 42, "status": "open", "pinned": true, "author": "{{author}}", "owner_id": "{{user}}", "note": null}""");

        Assert.True(filter.Matches(Row($$"""{"room": 42, "status": "open", "pinned": true, "author": "{{author.ToString().ToUpperInvariant()}}", "owner_id": "{{user}}", "note": null}""")));
        Assert.True(filter.Matches(Row($$"""{"room": 42, "status": "open", "pinned": true, "author": "{{author}}", "owner_id": "{{user}}"}""")));
        Assert.False(filter.Matches(Row($$"""{"room": 43, "status": "open", "pinned": true, "author": "{{author}}", "owner_id": "{{user}}"}""")));
        Assert.False(filter.Matches(Row($$"""{"room": "42", "status": "open", "pinned": true, "author": "{{author}}", "owner_id": "{{user}}"}""")));
        Assert.False(filter.Matches(Row($$"""{"room": 42, "status": "Open", "pinned": true, "author": "{{author}}", "owner_id": "{{user}}"}""")));
        Assert.False(filter.Matches(Row($$"""{"room": 42, "status": "open", "pinned": true, "author": "{{author}}", "owner_id": "{{UserId.New()}}"}""")));
        Assert.False(filter.Matches(Row($$"""{"room": 42, "status": "open", "pinned": true, "author": "{{author}}", "owner_id": "{{user}}", "note": "x"}""")));
        Assert.False(filter.Matches(Row($$"""{"room": 42, "status": "open", "pinned": true, "author": "not a uuid", "owner_id": "{{user}}"}""")));
        Assert.Equal(["room", "status", "pinned", "author", "owner_id", "note"], filter.Columns);
    }

    // covers: AC-5
    [Theory]
    [InlineData("""{}""", null)]
    [InlineData("""[]""", null)]
    [InlineData("""{"nothing": 1}""", "nothing")]
    [InlineData("""{"price": 1}""", "price")]
    [InlineData("""{"created_at": "2026-01-01T00:00:00Z"}""", "created_at")]
    [InlineData("""{"room": 1.5}""", "room")]
    [InlineData("""{"room": 1e3}""", "room")]
    [InlineData("""{"room": 99999999999999999999}""", "room")]
    [InlineData("""{"room": "42"}""", "room")]
    [InlineData("""{"status": "pending"}""", "status")]
    [InlineData("""{"title": null}""", "title")]
    [InlineData("""{"pinned": "true"}""", "pinned")]
    [InlineData("""{"author": "nope"}""", "author")]
    [InlineData("""{"owner_id": "0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b"}""", "owner_id")]
    [InlineData("""{"room": 1, "room": 2}""", "room")]
    [InlineData("""{"a1":1,"a2":1,"a3":1,"a4":1,"a5":1,"a6":1,"a7":1,"a8":1,"a9":1}""", null)]
    public void A_filter_refuses_what_it_cannot_compare(string json, string? field)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Null(RowFilter.TryRead(document.RootElement, Fields, out var named, out var problem));
        Assert.NotNull(problem);
        if (field is not null)
        {
            Assert.Equal(field, named);
        }
    }

    // covers: AC-5, AC-13
    [Fact]
    public void A_filter_no_longer_fits_when_its_column_changes()
    {
        var filter = Read("""{"room": 1, "status": "open"}""");
        Assert.True(filter.FitsTable(Fields));
        var changed = new Dictionary<string, ColumnSummary>(Fields, StringComparer.Ordinal) { ["room"] = new("room", "text", false, []) };
        Assert.False(filter.FitsTable(changed));
        var narrowed = new Dictionary<string, ColumnSummary>(Fields, StringComparer.Ordinal) { ["status"] = new("status", "enum", false, ["closed"]) };
        Assert.False(filter.FitsTable(narrowed));
        var gone = new Dictionary<string, ColumnSummary>(Fields, StringComparer.Ordinal);
        gone.Remove("room");
        Assert.False(filter.FitsTable(gone));
    }

    // covers: AC-15
    [Theory]
    [InlineData("not json", false)]
    [InlineData("[1]", false)]
    [InlineData("""{"id": "x"}""", false)]
    [InlineData("""{"type": 1}""", false)]
    [InlineData("""{"type": "ping", "extra": [1, 2]}""", true)]
    public void A_message_is_an_object_with_a_string_type(string text, bool ok)
    {
        using var message = ClientMessage.TryParse(Encoding.UTF8.GetBytes(text), out var problem);
        Assert.Equal(ok, message is not null);
        Assert.Equal(ok, problem is null);
    }

    // covers: AC-3
    [Theory]
    [InlineData("a", true)]
    [InlineData("chat-room_1", true)]
    [InlineData("", false)]
    [InlineData("a b", false)]
    [InlineData("é", false)]
    public void A_subscription_id_is_short_and_plain(string id, bool ok)
    {
        Assert.Equal(ok, ClientMessage.IsSubscriptionId(id));
        Assert.False(ClientMessage.IsSubscriptionId(new string('a', 65)));
    }

    // covers: AC-10, AC-11, AC-13
    [Fact]
    public void Control_events_end_or_change_only_their_own_caller()
    {
        var project = ProjectId.New();
        var user = UserId.New();
        var session = UserSessionId.New();
        var key = SigningKeyId.New();
        var caller = new ConnectionCaller(ActorType.User, user.Value, user, session, key, [], ["free"], DateTimeOffset.UnixEpoch.AddDays(10), "token");

        Assert.Null(Apply(caller, UserSessionEnded.Definition, new UserSessionEnded(UserSessionId.New(), user, project, "signed_out")).Ending);
        Assert.Equal(RealtimeErrors.SessionEnded, Apply(caller, UserSessionEnded.Definition, new UserSessionEnded(session, user, project, "signed_out")).Ending);
        Assert.Equal(RealtimeErrors.SessionEnded, Apply(caller, UserUpdated.Definition, new UserUpdated(user, project, ["blocked"], [], true)).Ending);
        Assert.Equal(["pro"], Apply(caller, UserUpdated.Definition, new UserUpdated(user, project, ["labels"], ["pro"], false)).Caller.Labels);
        Assert.Equal(["free"], Apply(caller, UserUpdated.Definition, new UserUpdated(UserId.New(), project, ["labels"], ["pro"], false)).Caller.Labels);
        Assert.Equal(RealtimeErrors.CredentialRevoked, Apply(caller, SigningKeyRevoked.Definition, new SigningKeyRevoked(key, project)).Ending);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(2), Apply(caller, SigningKeySuperseded.Definition, new SigningKeySuperseded(key, project, DateTimeOffset.UnixEpoch.AddDays(2))).Caller.ExpiresAt);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(10), Apply(caller, SigningKeySuperseded.Definition, new SigningKeySuperseded(key, project, DateTimeOffset.UnixEpoch.AddDays(20))).Caller.ExpiresAt);
        Assert.Equal(RealtimeErrors.ProjectGone, Apply(caller, ProjectDeleted.Definition, new ProjectDeleted(project, OrganizationId.New(), "Gone")).Ending);
    }

    private static ControlOutcome Apply<T>(ConnectionCaller caller, EventDefinition<T> definition, T payload)
    {
        var json = JsonSerializer.SerializeToElement(payload, definition.TypeInfo);
        var envelope = new EventEnvelope(EventId.New(), definition.Type, null, null, null, new EventActor(ActorType.System, null), DateTimeOffset.UnixEpoch, json);
        return ControlEvents.Apply(caller, new RecordedEvent(1, DateTimeOffset.UnixEpoch, envelope));
    }

    private static RowFilter Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return RowFilter.TryRead(document.RootElement.Clone(), Fields, out _, out var problem) ?? throw new InvalidOperationException(problem);
    }

    private static JsonElement Row(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
