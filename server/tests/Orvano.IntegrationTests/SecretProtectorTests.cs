using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.SecretsTestHelpers;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Protect and unprotect: the round trip, the limits, and every way a value refuses to open (spec 0009, AC-1, AC-2).</summary>
public sealed class SecretProtectorTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Value = "hunter2 ünïcødé 🔑";

    private OrvanoAppFactory _host = null!;
    private string _superuser = "";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var owner = await postgres.CreateDatabaseAsync();
        _superuser = postgres.SuperuserFor(owner);
        _host = await ApiTestHost.Create(owner, Keys(OrvanoAppFactory.NewMasterKey())).StartAsync(Cancel);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    // ---- AC-1 ------------------------------------------------------------------------------------------------

    public static TheoryData<bool> Scopes => [true, false];

    [Theory]
    [MemberData(nameof(Scopes))]
    public async Task A_value_round_trips_and_is_45_bytes_longer_in_the_version_1_format(bool project)
    {
        var scope = project ? SecretScope.ForProject(ProjectId.New()) : SecretScope.Instance;

        var bytes = await _host.ProtectAsync(scope, Value);

        Assert.Equal(Value, await _host.UnprotectAsync(scope, bytes));
        Assert.Equal(SecretFormat.Utf8.GetByteCount(Value) + 45, bytes.Length);
        Assert.Equal(0x01, bytes[0]);
    }

    [Fact]
    public async Task Protecting_the_same_value_twice_gives_different_bytes()
    {
        var scope = SecretScope.ForProject(ProjectId.New());
        var first = await _host.ProtectAsync(scope, Value);
        var second = await _host.ProtectAsync(scope, Value);

        Assert.NotEqual(first, second);
        Assert.Equal(first[..17], second[..17]);
    }

    [Fact]
    public async Task A_value_of_65536_bytes_round_trips_and_the_limits_refuse_the_rest()
    {
        var scope = SecretScope.ForProject(ProjectId.New());
        var largest = new string('x', SecretValue.MaxBytes);

        Assert.Equal(largest, await _host.UnprotectAsync(scope, await _host.ProtectAsync(scope, largest)));
        Assert.Throws<ArgumentException>(() => new SecretValue(""));
        Assert.Throws<ArgumentException>(() => new SecretValue(new string('x', SecretValue.MaxBytes + 1)));
        Assert.Throws<ArgumentException>(() => new SecretValue(new string('é', (SecretValue.MaxBytes / 2) + 1)));
        Assert.Throws<ArgumentException>(() => new SecretValue("lone " + '\ud800' + " surrogate"));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("Email.smtp")]
    [InlineData("email..smtp")]
    [InlineData("a.b.c.d.e")]
    [InlineData("email.smtp\n")]
    [InlineData("1email.smtp")]
    [InlineData("email.smtp-password")]
    [InlineData("")]
    public async Task A_purpose_that_breaks_the_grammar_is_refused(string purpose) =>
        await Assert.ThrowsAsync<ArgumentException>(() => _host.ProtectAsync(SecretScope.Instance, Value, purpose: purpose));

    [Fact]
    public async Task A_purpose_over_100_characters_is_refused_and_one_of_100_is_allowed()
    {
        var hundred = "a." + new string('b', 98);
        var scope = SecretScope.ForProject(ProjectId.New());

        Assert.Equal(Value, await _host.UnprotectAsync(scope, await _host.ProtectAsync(scope, Value, purpose: hundred), purpose: hundred));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.ProtectAsync(scope, Value, purpose: hundred + "c"));
    }

    [Fact]
    public async Task An_empty_or_invalid_context_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _host.ProtectAsync(SecretScope.Instance, Value, context: ""));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.ProtectAsync(SecretScope.Instance, Value, context: "lone " + '\ud800'));
    }

    [Fact]
    public async Task A_context_is_null_or_1_to_200_characters()
    {
        var scope = SecretScope.ForProject(ProjectId.New());
        var longest = new string('c', 200);

        Assert.Equal(Value, await _host.UnprotectAsync(scope, await _host.ProtectAsync(scope, Value, context: null), context: null));
        Assert.Equal(Value, await _host.UnprotectAsync(scope, await _host.ProtectAsync(scope, Value, context: longest), context: longest));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.ProtectAsync(scope, Value, context: longest + "c"));
    }

    [Fact]
    public async Task The_default_scope_is_refused_by_both_calls()
    {
        var bytes = await _host.ProtectAsync(SecretScope.Instance, Value);

        await Assert.ThrowsAsync<ArgumentException>(() => _host.ProtectAsync(default, Value));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.UnprotectAsync(default, bytes));
        Assert.Equal(0L, await ScalarAsync<long>(_superuser, "SELECT count(*) FROM core.data_keys WHERE project_id = '00000000-0000-0000-0000-000000000000'", Cancel));
    }

    // ---- AC-2 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_value_opens_only_under_its_scope_purpose_and_context()
    {
        var project = SecretScope.ForProject(ProjectId.New());
        var other = SecretScope.ForProject(ProjectId.New());
        await _host.ProtectAsync(other, "makes the other project's key");
        var bytes = await _host.ProtectAsync(project, Value, context: "row-1");
        var instance = await _host.ProtectAsync(SecretScope.Instance, Value, context: "row-1");

        Assert.Equal(SecretFailure.AuthenticationFailed, await FailureAsync(() => _host.UnprotectAsync(other, bytes, context: "row-1")));
        Assert.Equal(SecretFailure.AuthenticationFailed, await FailureAsync(() => _host.UnprotectAsync(SecretScope.Instance, bytes, context: "row-1")));
        Assert.Equal(SecretFailure.AuthenticationFailed, await FailureAsync(() => _host.UnprotectAsync(project, instance, context: "row-1")));
        Assert.Equal(SecretFailure.AuthenticationFailed, await FailureAsync(() => _host.UnprotectAsync(project, bytes, context: "row-1", purpose: "test.other.value")));
        Assert.Equal(SecretFailure.AuthenticationFailed, await FailureAsync(() => _host.UnprotectAsync(project, bytes, context: "row-2")));
        Assert.Equal(SecretFailure.AuthenticationFailed, await FailureAsync(() => _host.UnprotectAsync(project, bytes, context: null)));
        Assert.Equal(Value, await _host.UnprotectAsync(project, bytes, context: "row-1"));
    }

    // The byte classes after the version and the data key ID: the nonce, the body and the tag.
    [Theory]
    [InlineData(17)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(-1)]
    public async Task A_changed_byte_in_the_nonce_body_or_tag_fails_authentication(int position)
    {
        var scope = SecretScope.ForProject(ProjectId.New());
        var bytes = await _host.ProtectAsync(scope, Value);
        bytes[position < 0 ? bytes.Length + position : position] ^= 0x01;

        Assert.Equal(SecretFailure.AuthenticationFailed, await FailureAsync(() => _host.UnprotectAsync(scope, bytes)));
    }

    [Fact]
    public async Task A_changed_data_key_id_fails_authentication_against_another_key_and_finds_no_key_otherwise()
    {
        var scope = SecretScope.ForProject(ProjectId.New());
        var otherScope = SecretScope.ForProject(ProjectId.New());
        var bytes = await _host.ProtectAsync(scope, Value);
        var other = await _host.ProtectAsync(otherScope, Value);

        var pointed = bytes.ToArray();
        other.AsSpan(1, 16).CopyTo(pointed.AsSpan(1));
        var unknown = bytes.ToArray();
        unknown[16] ^= 0x01;

        Assert.Equal(SecretFailure.AuthenticationFailed, await FailureAsync(() => _host.UnprotectAsync(scope, pointed)));
        Assert.Equal(SecretFailure.KeyNotFound, await FailureAsync(() => _host.UnprotectAsync(scope, unknown)));
    }

    [Fact]
    public async Task An_unknown_version_or_a_value_shorter_than_46_bytes_is_an_unknown_format()
    {
        var scope = SecretScope.ForProject(ProjectId.New());
        var bytes = await _host.ProtectAsync(scope, "x");
        var version = bytes.ToArray();
        version[0] = 0x02;

        Assert.Equal(46, bytes.Length);
        Assert.Equal(SecretFailure.UnknownFormat, await FailureAsync(() => _host.UnprotectAsync(scope, version)));
        Assert.Equal(SecretFailure.UnknownFormat, await FailureAsync(() => _host.UnprotectAsync(scope, bytes[..45])));
        Assert.Equal(SecretFailure.UnknownFormat, await FailureAsync(() => _host.UnprotectAsync(scope, [])));
    }

    [Fact]
    public async Task A_changed_wrapped_key_row_fails_authentication_and_logs_the_data_key()
    {
        var project = ProjectId.New();
        var scope = SecretScope.ForProject(project);
        var bytes = await _host.ProtectAsync(scope, Value);
        var id = await ScalarAsync<Guid>(_superuser, "SELECT id FROM core.data_keys WHERE project_id = $1", Cancel, project.Value);

        await ExecuteAsync(_superuser, "UPDATE core.data_keys SET wrapped_key = set_byte(wrapped_key, 30, get_byte(wrapped_key, 30) # 1) WHERE id = $1", Cancel, id);

        Assert.Equal(SecretFailure.AuthenticationFailed, await FailureAsync(() => _host.UnprotectAsync(scope, bytes)));
        Assert.Contains(_host.Logs.Entries, e => e.Level == LogLevel.Error && e.Message == $"Data key {id} failed to unwrap: the row was changed");
    }

    [Fact]
    public async Task A_wrapped_key_row_with_another_version_byte_is_an_unknown_format()
    {
        var project = ProjectId.New();
        var scope = SecretScope.ForProject(project);
        var bytes = await _host.ProtectAsync(scope, Value);

        await ExecuteAsync(_superuser, "UPDATE core.data_keys SET wrapped_key = set_byte(wrapped_key, 0, 2) WHERE project_id = $1", Cancel, project.Value);

        Assert.Equal(SecretFailure.UnknownFormat, await FailureAsync(() => _host.UnprotectAsync(scope, bytes)));
        Assert.Equal(SecretFailure.UnknownFormat, await FailureAsync(() => _host.ProtectAsync(scope, Value)));
    }

    [Fact]
    public async Task A_wrapped_key_row_of_the_wrong_length_is_refused_by_the_table()
    {
        var project = ProjectId.New();
        await _host.ProtectAsync(SecretScope.ForProject(project), Value);

        await AssertPostgresErrorAsync("23514", () => ExecuteAsync(_superuser, "UPDATE core.data_keys SET wrapped_key = wrapped_key || '\\x00'::bytea WHERE project_id = $1", Cancel, project.Value));
    }

    [Fact]
    public async Task No_failure_message_carries_the_plaintext_or_the_context()
    {
        var scope = SecretScope.ForProject(ProjectId.New());
        var bytes = await _host.ProtectAsync(scope, Value, context: "context-that-is-private");
        bytes[^1] ^= 0x01;

        var exception = await Assert.ThrowsAsync<SecretProtectionException>(() => _host.UnprotectAsync(scope, bytes, context: "context-that-is-private"));

        Assert.DoesNotContain(Value, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("context-that-is-private", exception.Message, StringComparison.Ordinal);
        Assert.Contains("authentication_failed", exception.Message, StringComparison.Ordinal);
        Assert.Contains(SecretProbes.Purpose, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("context-that-is-private", _host.Logs.AllText, StringComparison.Ordinal);
    }
}
