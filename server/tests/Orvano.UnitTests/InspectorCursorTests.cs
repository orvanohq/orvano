using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Realtime.Connections;
using Orvano.Modules.Realtime.Inspector;
using Orvano.Modules.Realtime.Resume;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The inspector cursor of spec 0050 ("Cursor"): signed, masked, bound to one project and one account.</summary>
public sealed class InspectorCursorTests
{
    private static readonly ProjectId Project = ProjectId.New();
    private static readonly DateTimeOffset Opened = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Issued = Opened.AddMinutes(3);
    private static readonly Actor Account = new(ActorType.Account, Guid.NewGuid(), "Ada");

    // A keyed hash like the real one: a key per purpose.
    private sealed class Hmac(byte[] key) : IKeyedHash
    {
        public byte[] Compute(string purpose, ReadOnlySpan<byte> data) =>
            HMACSHA256.HashData(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(purpose)), data);
    }

    private static readonly Hmac Key = new(RandomNumberGenerator.GetBytes(32));

    private static byte[] Binding(Actor actor) => InspectorCursor.Binding(Project, actor);

    // covers: AC-4
    [Fact]
    public void A_cursor_is_ins_and_66_base64url_characters_and_reads_back_for_its_binding()
    {
        var cursor = InspectorCursor.Issue(Key, Binding(Account), new InspectorPoint(98_765, Issued, Opened));
        Assert.Matches("^ins_[A-Za-z0-9_-]{66}$", cursor);

        Assert.True(InspectorCursor.TryRead(Key, Binding(Account), cursor, out var point));
        Assert.Equal(98_765, point.Position);
        Assert.Equal(Issued, point.IssuedAt);
        Assert.Equal(Opened, point.OpenedAt);
    }

    // covers: AC-4
    [Fact]
    public void The_text_hides_the_position_and_changes_every_time()
    {
        var first = InspectorCursor.Issue(Key, Binding(Account), new InspectorPoint(0, Issued, Opened));
        var second = InspectorCursor.Issue(Key, Binding(Account), new InspectorPoint(0, Issued, Opened));
        Assert.NotEqual(first, second);
    }

    // covers: AC-4, AC-9 (a CLI login is the same account), AC-10
    [Fact]
    public void Another_project_another_account_another_key_or_a_changed_byte_is_refused()
    {
        var cursor = InspectorCursor.Issue(Key, Binding(Account), new InspectorPoint(5, Issued, Opened));
        Assert.True(InspectorCursor.TryRead(Key, Binding(Account with { Name = "Ada on the CLI" }), cursor, out _));

        Assert.False(InspectorCursor.TryRead(Key, InspectorCursor.Binding(ProjectId.New(), Account), cursor, out _));
        Assert.False(InspectorCursor.TryRead(Key, Binding(new Actor(ActorType.Account, Guid.NewGuid(), "Grace")), cursor, out _));
        Assert.False(InspectorCursor.TryRead(Key, Binding(new Actor(ActorType.ApiKey, Account.Id, null)), cursor, out _));
        Assert.False(InspectorCursor.TryRead(new Hmac(RandomNumberGenerator.GetBytes(32)), Binding(Account), cursor, out _));

        for (var i = InspectorCursor.Prefix.Length; i < cursor.Length; i++)
        {
            var changed = cursor[..i] + (cursor[i] == 'A' ? 'B' : 'A') + cursor[(i + 1)..];
            Assert.False(InspectorCursor.TryRead(Key, Binding(Account), changed, out _));
        }
    }

    // covers: AC-4
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ins_")]
    [InlineData("ins_!!!!")]
    [InlineData("INS_AAAA")]
    [InlineData("ins_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Malformed_text_is_refused_without_throwing(string? text) =>
        Assert.False(InspectorCursor.TryRead(Key, Binding(Account), text, out _));

    // covers: AC-4
    [Fact]
    public void Text_past_the_length_limit_is_refused_before_decoding() =>
        Assert.False(InspectorCursor.TryRead(Key, Binding(Account), "ins_" + new string('A', InspectorCursor.MaxLength), out _));

    // covers: AC-4
    [Fact]
    public void A_resume_cursor_never_passes_as_an_inspector_cursor_or_back()
    {
        var resumeBinding = ResumeCursor.Binding(Project, ConnectionCaller.Guest);
        var resume = ResumeCursor.Issue(Key, resumeBinding, 5, Issued);
        Assert.False(InspectorCursor.TryRead(Key, Binding(Account), "ins_" + resume[4..], out _));

        var inspector = InspectorCursor.Issue(Key, Binding(Account), new InspectorPoint(5, Issued, Opened));
        Assert.False(ResumeCursor.TryRead(Key, resumeBinding, "rsm_" + inspector[4..], out _));
    }
}
