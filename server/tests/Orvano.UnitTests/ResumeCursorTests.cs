using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Realtime;
using Orvano.Modules.Realtime.Connections;
using Orvano.Modules.Realtime.Resume;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The resume cursor of spec 0046 ("Cursor"): signed, masked and bound to one project and one credential.</summary>
public sealed class ResumeCursorTests
{
    private static readonly ProjectId Project = ProjectId.New();
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    // A keyed hash like the real one: a key per purpose, so the mask and the tag never share one.
    private sealed class Hmac(byte[] key) : IKeyedHash
    {
        public byte[] Compute(string purpose, ReadOnlySpan<byte> data)
        {
            Assert.Contains(purpose, (string[])[ResumeCursor.MaskPurpose, ResumeCursor.TagPurpose]);
            return HMACSHA256.HashData(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(purpose)), data);
        }
    }

    private static readonly Hmac Key = new(RandomNumberGenerator.GetBytes(32));

    private static ConnectionCaller User(UserId user, UserSessionId session) =>
        new(ActorType.User, user.Value, user, session, null, [], [], null, "token");

    private static ConnectionCaller Key_(Guid id) => new(ActorType.ApiKey, id, null, null, null, ["realtime.read"], [], null, "ork_x");

    private static ConnectionCaller Agent(Guid id) => new(ActorType.Agent, id, null, null, null, ["realtime.read"], [], null, "ora_x");

    // covers: AC-1, AC-6
    [Fact]
    public void A_cursor_is_rsm_and_55_base64url_characters_and_reads_back_for_its_binding()
    {
        var binding = ResumeCursor.Binding(Project, ConnectionCaller.Guest);
        var cursor = ResumeCursor.Issue(Key, binding, 12_345, Now);
        Assert.Matches("^rsm_[A-Za-z0-9_-]{55}$", cursor);

        Assert.True(ResumeCursor.TryRead(Key, binding, cursor, out var point));
        Assert.Equal(12_345, point.Position);
        Assert.Equal(Now, point.IssuedAt);
    }

    // covers: AC-1
    [Fact]
    public void The_text_shows_neither_the_position_nor_the_time()
    {
        var binding = ResumeCursor.Binding(Project, ConnectionCaller.Guest);
        var first = ResumeCursor.Issue(Key, binding, 7, Now);
        var second = ResumeCursor.Issue(Key, binding, 7, Now);
        Assert.NotEqual(first, second);

        // The body (bytes 9 to 24) never holds the plain position and time.
        var raw = Base64Url.DecodeFromChars(first.AsSpan(4));
        var plain = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(plain, 7);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(plain.AsSpan(8), Now.ToUnixTimeMilliseconds());
        Assert.False(raw.AsSpan(9, 16).SequenceEqual(plain));
    }

    // covers: AC-6
    [Fact]
    public void A_cursor_verifies_only_for_the_same_project_and_credential()
    {
        var user = UserId.New();
        var session = UserSessionId.New();
        var key = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var mine = ResumeCursor.Binding(Project, User(user, session));
        var cursor = ResumeCursor.Issue(Key, mine, 1, Now);

        Assert.True(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, User(user, session)), cursor, out _));
        // The same caller with other labels or another expiry is still the same credential.
        Assert.True(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, User(user, session).WithLabels(["pro"]).WithExpiry(Now)), cursor, out _));

        Assert.False(ResumeCursor.TryRead(Key, ResumeCursor.Binding(ProjectId.New(), User(user, session)), cursor, out _));
        Assert.False(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, User(user, UserSessionId.New())), cursor, out _));
        Assert.False(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, User(UserId.New(), session)), cursor, out _));
        Assert.False(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, ConnectionCaller.Guest), cursor, out _));
        Assert.False(ResumeCursor.TryRead(new Hmac(RandomNumberGenerator.GetBytes(32)), mine, cursor, out _));

        var keyCursor = ResumeCursor.Issue(Key, ResumeCursor.Binding(Project, Key_(key)), 1, Now);
        Assert.True(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, Key_(key)), keyCursor, out _));
        Assert.False(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, Key_(Guid.NewGuid())), keyCursor, out _));
        // An agent token with the same ID as a key is still another credential.
        Assert.False(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, Agent(key)), keyCursor, out _));

        var agentCursor = ResumeCursor.Issue(Key, ResumeCursor.Binding(Project, Agent(agent)), 1, Now);
        Assert.False(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, Agent(Guid.NewGuid())), agentCursor, out _));

        var guestCursor = ResumeCursor.Issue(Key, ResumeCursor.Binding(Project, ConnectionCaller.Guest), 1, Now);
        Assert.True(ResumeCursor.TryRead(Key, ResumeCursor.Binding(Project, ConnectionCaller.Guest), guestCursor, out _));
        Assert.False(ResumeCursor.TryRead(Key, mine, guestCursor, out _));
    }

    // covers: AC-6, AC-8
    [Fact]
    public void Changed_truncated_or_foreign_text_is_refused()
    {
        var binding = ResumeCursor.Binding(Project, ConnectionCaller.Guest);
        var cursor = ResumeCursor.Issue(Key, binding, 99, Now);
        var raw = Base64Url.DecodeFromChars(cursor.AsSpan(4));

        // One flipped bit in the version, the nonce, the masked body and the tag.
        foreach (var at in (int[])[0, 4, 12, 30])
        {
            var changed = (byte[])raw.Clone();
            changed[at] ^= 1;
            Assert.False(ResumeCursor.TryRead(Key, binding, "rsm_" + Base64Url.EncodeToString(changed), out _));
        }

        var version2 = (byte[])raw.Clone();
        version2[0] = 2;
        Assert.False(ResumeCursor.TryRead(Key, binding, "rsm_" + Base64Url.EncodeToString(version2), out _));
        Assert.False(ResumeCursor.TryRead(Key, binding, cursor[..^1], out _));
        Assert.False(ResumeCursor.TryRead(Key, binding, cursor + "A", out _));
        Assert.False(ResumeCursor.TryRead(Key, binding, "xyz_" + cursor[4..], out _));
        Assert.False(ResumeCursor.TryRead(Key, binding, cursor[4..], out _));
        Assert.False(ResumeCursor.TryRead(Key, binding, "rsm_!!!", out _));
        Assert.False(ResumeCursor.TryRead(Key, binding, "", out _));
        Assert.False(ResumeCursor.TryRead(Key, binding, null, out _));
        Assert.False(ResumeCursor.TryRead(Key, binding, "rsm_" + new string('A', 200), out _));
        Assert.False(ResumeCursor.TryRead(Key, binding, "evt_01JZ0000000000000000000000", out _));
    }

    // covers: AC-8
    [Fact]
    public void The_resume_settings_have_their_ranges()
    {
        var validator = new RealtimeOptionsValidator();
        Assert.True(validator.Validate(null, new RealtimeOptions()).Succeeded);
        Assert.Equal(TimeSpan.FromMinutes(2), new RealtimeOptions().ResumeWindow);

        Assert.False(validator.Validate(null, new RealtimeOptions { ResumeWindow = TimeSpan.FromSeconds(5) }).Succeeded);
        Assert.False(validator.Validate(null, new RealtimeOptions { ResumeWindow = TimeSpan.FromMinutes(16) }).Succeeded);
        Assert.False(validator.Validate(null, new RealtimeOptions { ResumeMaxScan = 999 }).Succeeded);
        Assert.False(validator.Validate(null, new RealtimeOptions { ResumeMaxEvents = 0 }).Succeeded);
        var over = validator.Validate(null, new RealtimeOptions { ResumeMaxEvents = 10_001 });
        Assert.False(over.Succeeded);
        Assert.Contains("Realtime:ResumeMaxEvents", over.FailureMessage, StringComparison.Ordinal);

        // A small send queue never stops startup: a replay is capped at half of it at run time.
        Assert.True(validator.Validate(null, new RealtimeOptions { SendQueueMessages = 100 }).Succeeded);
        Assert.False(validator.Validate(null, new RealtimeOptions { MaxConcurrentResumes = 0 }).Succeeded);
        Assert.False(validator.Validate(null, new RealtimeOptions { MaxConcurrentResumes = 257 }).Succeeded);
        Assert.True(validator.Validate(null, new RealtimeOptions { ResumeQueueTimeout = TimeSpan.Zero }).Succeeded);
        Assert.False(validator.Validate(null, new RealtimeOptions { ResumeQueueTimeout = TimeSpan.FromSeconds(61) }).Succeeded);
        Assert.False(validator.Validate(null, new RealtimeOptions { ResumeTimeout = TimeSpan.FromMilliseconds(500) }).Succeeded);
    }

    // covers: AC-8
    [Fact]
    public async Task The_gate_lets_in_at_most_its_slots_and_frees_them()
    {
        using var gate = new ResumeGate(Options.Create(new RealtimeOptions { MaxConcurrentResumes = 2, ResumeQueueTimeout = TimeSpan.Zero }));
        Assert.True(await gate.TryEnterAsync(TestContext.Current.CancellationToken));
        Assert.True(await gate.TryEnterAsync(TestContext.Current.CancellationToken));
        Assert.False(await gate.TryEnterAsync(TestContext.Current.CancellationToken));
        gate.Release();
        Assert.True(await gate.TryEnterAsync(TestContext.Current.CancellationToken));
    }
}
