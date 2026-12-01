using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The parts of spec 0009 that need no database: <see cref="SecretValue"/> (AC-9), the cache's lease rules (AC-12), the formats.</summary>
public sealed partial class SecretsUnitTests
{
    private const string Plain = "s3cr3t-value";

    // ---- AC-9: SecretValue -----------------------------------------------------------------------------------

    [Fact]
    public void A_secret_value_prints_redacted_everywhere_and_reveals_only_on_request()
    {
        var secret = new SecretValue(Plain);

        Assert.Equal("[redacted]", secret.ToString());
        Assert.Equal("value: [redacted]", $"value: {secret}");
        Assert.Equal("[redacted]", string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}", secret));
        Assert.Equal(Plain, secret.Reveal());
        Assert.DoesNotContain(Plain, new { Secret = secret }.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_secret_value_is_redacted_as_a_log_template_argument()
    {
        var logger = new CapturingLogger();
        var secret = new SecretValue(Plain);

        LogSecret(logger, secret);

        Assert.Equal("The secret is [redacted]", Assert.Single(logger.Messages));
    }

    [Fact]
    public void A_secret_value_is_written_as_redacted_json_and_read_from_a_json_string()
    {
        var json = JsonSerializer.Serialize(new Holder(new SecretValue(Plain)));
        var read = JsonSerializer.Deserialize<Holder>("""{"Value":"s3cr3t-value"}""")!;

        Assert.Equal("""{"Value":"[redacted]"}""", json);
        Assert.Equal(Plain, read.Value.Reveal());
    }

    [Theory]
    [InlineData("""{"Value":42}""")]
    [InlineData("""{"Value":{"x":"s3cr3t-value"}}""")]
    [InlineData("""{"Value":""}""")]
    [InlineData("""{"Value":"\ud800 s3cr3t-value"}""")]
    public void A_json_token_that_is_not_a_valid_secret_fails_without_repeating_the_value(string json)
    {
        var exception = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Holder>(json));

        Assert.DoesNotContain(Plain, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_json_string_over_65536_bytes_fails()
    {
        var json = JsonSerializer.Serialize(new { Value = new string('x', SecretValue.MaxBytes + 1) });

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Holder>(json));
    }

    [Fact]
    public void Two_secret_values_compare_in_fixed_time_with_no_value_equality()
    {
        var a = new SecretValue(Plain);

        Assert.True(a.FixedTimeEquals(new SecretValue(Plain)));
        Assert.False(a.FixedTimeEquals(new SecretValue(Plain + "x")));
        Assert.False(a.Equals(new SecretValue(Plain)));
    }

    [Fact]
    public void The_default_scope_is_invalid_and_the_text_forms_are_fixed()
    {
        var id = Guid.Parse("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b");

        Assert.Equal("instance", SecretScope.Instance.ToString());
        Assert.Equal("project/0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b", SecretScope.ForProject(ProjectId.From(id)).ToString());
        Assert.Equal("invalid", default(SecretScope).ToString());
        Assert.Throws<ArgumentException>(() => SecretFormat.RequireScope(default));
        Assert.NotEqual(SecretScope.Instance, SecretScope.ForProject(ProjectId.From(id)));
    }

    [Fact]
    public void A_sealed_value_opens_only_with_the_same_bound_data()
    {
        var key = SecretFormat.NewDataKey();
        var id = Guid.CreateVersion7();
        var scope = SecretScope.ForProject(ProjectId.New());
        var plaintext = SecretFormat.Utf8.GetBytes(Plain);

        var sealedValue = SecretFormat.Seal(id, key, scope, "a.b", "ctx", plaintext);

        Assert.Equal(plaintext.Length + SecretFormat.Overhead, sealedValue.Length);
        Assert.Equal(id, SecretFormat.DataKeyIdOf(sealedValue));
        Assert.True(SecretFormat.TryOpen(key, scope, "a.b", "ctx", sealedValue, out var opened));
        Assert.Equal(plaintext, opened);
        Assert.False(SecretFormat.TryOpen(key, scope, "a.c", "ctx", sealedValue, out _));
        Assert.False(SecretFormat.TryOpen(key, scope, "a.b", null, sealedValue, out _));
        Assert.False(SecretFormat.TryOpen(key, SecretScope.Instance, "a.b", "ctx", sealedValue, out _));
    }

    [Fact]
    public void A_wrapped_key_opens_only_under_its_id_and_scope()
    {
        var wrapping = SecretFormat.NewDataKey();
        var key = SecretFormat.NewDataKey();
        var id = Guid.CreateVersion7();
        var scope = SecretScope.ForProject(ProjectId.New());

        var wrapped = SecretFormat.Wrap(wrapping, id, scope, key);

        Assert.Equal(61, wrapped.Length);
        Assert.Equal(key, SecretFormat.Unwrap(wrapping, id, scope, wrapped));
        Assert.Equal(SecretFailure.AuthenticationFailed, Assert.Throws<SecretProtectionException>(() => SecretFormat.Unwrap(wrapping, Guid.CreateVersion7(), scope, wrapped)).Reason);
        Assert.Equal(SecretFailure.AuthenticationFailed, Assert.Throws<SecretProtectionException>(() => SecretFormat.Unwrap(wrapping, id, SecretScope.Instance, wrapped)).Reason);
        Assert.Equal(SecretFailure.UnknownFormat, Assert.Throws<SecretProtectionException>(() => SecretFormat.Unwrap(wrapping, id, scope, wrapped.AsSpan(0, 60))).Reason);
    }

    [Fact]
    public void A_master_key_id_is_16_hex_characters_derived_from_the_key()
    {
        var key = new byte[32].Select((_, i) => (byte)i).ToArray();

        var id = MasterKeyMaterial.IdOf(key);

        Assert.Matches("^[0-9a-f]{16}$", id);
        Assert.Equal(id, MasterKeyMaterial.IdOf(key));
        Assert.NotEqual(id, MasterKeyMaterial.IdOf(key.Reverse().ToArray()));
    }

    // ---- AC-12: the data key cache ---------------------------------------------------------------------------

    // covers: AC-12 (default 5 minutes) and the rewrap batch default of 100.
    [Fact]
    public void The_settings_default_to_a_5_minute_cache_and_batches_of_100()
    {
        var options = new SecretsOptions();

        Assert.Equal(TimeSpan.FromMinutes(5), options.DataKeyCacheTtl);
        Assert.Equal(100, options.RewrapBatchSize);
    }

    private static DataKeyCache Cache(Clock clock, string ttl = "00:05:00") =>
        new(Options.Create(new SecretsOptions { DataKeyCacheTtl = TimeSpan.Parse(ttl, System.Globalization.CultureInfo.InvariantCulture) }), clock);

    [Fact]
    public void An_entry_is_found_by_scope_and_by_id_and_is_gone_with_zeroed_bytes_after_the_ttl()
    {
        var clock = new Clock();
        var cache = Cache(clock);
        var scope = SecretScope.ForProject(ProjectId.New());
        var id = Guid.CreateVersion7();
        Assert.True(cache.Offer(scope, id, SecretFormat.NewDataKey()));
        var bytes = cache.KeyArrayOf(id)!;

        Assert.True(cache.TryRent(scope, out var byScope));
        byScope.Dispose();
        Assert.True(cache.TryRent(id, out var byId));
        byId.Dispose();

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(cache.TryRent(scope, out _));
        Assert.False(cache.TryRent(id, out _));
        Assert.All(bytes, b => Assert.Equal(0, b));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void A_rented_entry_keeps_its_bytes_until_it_is_returned()
    {
        var clock = new Clock();
        var cache = Cache(clock);
        var scope = SecretScope.Instance;
        var id = Guid.CreateVersion7();
        cache.Offer(scope, id, SecretFormat.NewDataKey());
        var bytes = cache.KeyArrayOf(id)!;
        Assert.True(cache.TryRent(id, out var lease));

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.False(cache.TryRent(id, out _));
        Assert.Contains(bytes, b => b != 0);
        Assert.True(lease.Key.SequenceEqual(bytes));

        lease.Dispose();
        Assert.All(bytes, b => Assert.Equal(0, b));
    }

    [Fact]
    public void The_cache_holds_at_most_1000_entries_and_drops_the_one_that_expires_first()
    {
        var clock = new Clock();
        var cache = Cache(clock);
        var first = Guid.CreateVersion7();
        cache.Offer(SecretScope.ForProject(ProjectId.New()), first, SecretFormat.NewDataKey());
        for (var i = 0; i < 1000; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            cache.Offer(SecretScope.ForProject(ProjectId.New()), Guid.CreateVersion7(), SecretFormat.NewDataKey());
        }

        Assert.Equal(1000, cache.Count);
        Assert.False(cache.TryRent(first, out _));
    }

    [Fact]
    public void A_ttl_of_zero_caches_nothing()
    {
        var cache = Cache(new Clock(), "00:00:00");
        var id = Guid.CreateVersion7();

        Assert.False(cache.Offer(SecretScope.Instance, id, SecretFormat.NewDataKey()));
        Assert.False(cache.TryRent(id, out _));
    }

    [Fact]
    public void A_tombstone_refuses_the_project_for_one_ttl_and_evicts_its_entry()
    {
        var clock = new Clock();
        var cache = Cache(clock);
        var project = ProjectId.New();
        var id = Guid.CreateVersion7();
        cache.Offer(SecretScope.ForProject(project), id, SecretFormat.NewDataKey());
        var bytes = cache.KeyArrayOf(id)!;

        cache.Remove(project);

        Assert.All(bytes, b => Assert.Equal(0, b));
        Assert.False(cache.Offer(SecretScope.ForProject(project), id, SecretFormat.NewDataKey()));
        Assert.True(cache.Offer(SecretScope.ForProject(ProjectId.New()), Guid.CreateVersion7(), SecretFormat.NewDataKey()));
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(cache.Offer(SecretScope.ForProject(project), id, SecretFormat.NewDataKey()));
    }

    [Fact]
    public void An_offered_key_is_copied_so_the_caller_may_zero_its_own()
    {
        var cache = Cache(new Clock());
        var key = SecretFormat.NewDataKey();
        var original = key.ToArray();
        var id = Guid.CreateVersion7();
        cache.Offer(SecretScope.Instance, id, key);

        Array.Clear(key);

        Assert.True(cache.TryRent(id, out var lease));
        using (lease)
        {
            Assert.True(lease.Key.SequenceEqual(original));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The secret is {Secret}")]
    private static partial void LogSecret(ILogger logger, SecretValue secret);

    private sealed record Holder(SecretValue Value);

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
