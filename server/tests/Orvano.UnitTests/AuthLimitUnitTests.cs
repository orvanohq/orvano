using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Modules.Auth;
using Orvano.Modules.Auth.Security;

namespace Orvano.UnitTests;

/// <summary>
/// The counting rules of the auth limits that need no database (spec 0026, AC-9): atomic per key, per address first,
/// no address skips the per address limit, the cap evicts the earliest ending key, and the sweep removes ended windows.
/// The instance limits (the console recovery) exercise them, since they read no project settings.
/// </summary>
public sealed class AuthLimitUnitTests : IDisposable
{
    private readonly TestMeterFactory _meters = new();
    private readonly NpgsqlDataSource _database = NpgsqlDataSource.Create("Host=unused.invalid");

    [Fact]
    public async Task Of_many_parallel_requests_from_one_address_at_most_max_pass()
    {
        var limiter = Limiter(new Clock(DateTimeOffset.UtcNow), perIp: 10, perEmail: 10_000);

        var passed = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() =>
            limiter.CheckInstance(IPAddress.Parse("10.0.0.1"), $"user{i}@example.com") is null)));

        Assert.Equal(10, passed.Count(p => p));
    }

    [Fact]
    public void A_request_refused_by_address_does_not_count_per_email_and_retry_after_is_the_refusing_key_window_end()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var limiter = Limiter(clock, perIp: 1, perEmail: 1);
        var first = IPAddress.Parse("10.0.0.1");

        Assert.Null(limiter.CheckInstance(first, "ada@example.com"));
        clock.Now += TimeSpan.FromMinutes(10);
        var refused = limiter.CheckInstance(first, "grace@example.com");
        Assert.NotNull(refused);
        Assert.Equal("3000", refused.Headers!["Retry-After"]);

        // grace was not counted: another address still sends to her once.
        Assert.Null(limiter.CheckInstance(IPAddress.Parse("10.0.0.2"), "grace@example.com"));
        var forEmail = limiter.CheckInstance(IPAddress.Parse("10.0.0.3"), " GRACE@example.com");
        Assert.NotNull(forEmail);
        Assert.Contains("for this email", forEmail.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_request_with_no_address_skips_the_address_limit_and_still_counts_per_email()
    {
        var limiter = Limiter(new Clock(DateTimeOffset.UtcNow), perIp: 1, perEmail: 2);

        Assert.Null(limiter.CheckInstance(null, "ada@example.com"));
        Assert.Null(limiter.CheckInstance(null, "ada@example.com"));
        Assert.NotNull(limiter.CheckInstance(null, "ada@example.com"));
        Assert.Equal(0, limiter.Tracked(AuthLimitNames.AccountRecoveryPerIp));
    }

    [Fact]
    public void A_full_table_sweeps_then_evicts_the_earliest_ending_key_and_never_leaves_a_new_key_untracked()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var limiter = Limiter(clock, perIp: 1, perEmail: 10_000, maxKeys: 1_000);
        for (var i = 0; i < 1_000; i++)
        {
            Assert.Null(limiter.CheckInstance(Address(i), $"user{i}@example.com"));
            clock.Now += TimeSpan.FromMilliseconds(1);
        }

        var evictions = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.auth.limit_evictions" && instrument.Meter.Name == AuthMetrics.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref evictions, value));
        listener.Start();

        // The 1,001st address is tracked, and the first one (the earliest ending) was evicted, so it may send again.
        Assert.Null(limiter.CheckInstance(Address(1_000), "new@example.com"));
        Assert.NotNull(limiter.CheckInstance(Address(1_000), "new2@example.com"));
        Assert.Equal(1_000, limiter.Tracked(AuthLimitNames.AccountRecoveryPerIp));
        Assert.True(Interlocked.Read(ref evictions) >= 1);
        Assert.NotNull(limiter.CheckInstance(Address(999), "again@example.com"));

        // Once windows end, a sweep removes them all.
        clock.Now += TimeSpan.FromHours(2);
        limiter.Sweep();
        Assert.Equal(0, limiter.Tracked(AuthLimitNames.AccountRecoveryPerIp));
    }

    [Fact]
    public void Limits_off_count_nothing()
    {
        var limiter = Limiter(new Clock(DateTimeOffset.UtcNow), perIp: 1, perEmail: 1, enabled: false);
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(limiter.CheckInstance(IPAddress.Parse("10.0.0.1"), "ada@example.com"));
        }
    }

    [Theory]
    [InlineData("{\"limits\": {\"sign_in_per_ip\": {\"max\": 0, \"window_seconds\": 300}, \"email_per_ip\": {\"max\": 50, \"window_seconds\": 3600}}, \"password_min_length\": 99}", "limits.sign_in_per_ip,password_min_length")]
    [InlineData("{\"limits\": {\"unknown\": {\"max\": 1, \"window_seconds\": 60}}, \"sign_in_lock\": {\"max_failures\": 3, \"window_seconds\": 61}}", "limits.unknown,sign_in_lock")]
    [InlineData("[]", "overrides")]
    public void A_stored_value_that_no_longer_validates_falls_back_to_its_default_field_by_field(string json, string dropped)
    {
        var names = new List<string>();
        var overrides = SecurityOverrides.Parse(json, names);
        Assert.Equal(dropped, string.Join(",", names));
        var settings = SecuritySettings.Resolve(overrides, new AuthOptions(), null);
        Assert.Equal(30, settings.Limits[AuthLimitNames.SignInPerIp].Max);
        Assert.Equal(8, settings.PasswordMinLength);
        Assert.Equal(5, settings.SignInLock.Max);
    }

    [Fact]
    public void Overrides_round_trip_and_changed_names_only_the_settings_whose_effective_value_differs()
    {
        var options = new AuthOptions();
        var overrides = new SecurityOverrides(
            new Dictionary<string, CountWindow> { [AuthLimitNames.EmailPerIp] = new(50, 3_600), [AuthLimitNames.SignInPerIp] = new(30, 300) },
            new CountWindow(3, 900), 12, false);
        var parsed = SecurityOverrides.Parse(overrides.ToJson(), []);
        Assert.Equal(overrides.ToJson(), parsed.ToJson());

        var before = SecuritySettings.Resolve(SecurityOverrides.None, options, null);
        var after = SecuritySettings.Resolve(parsed, options, null);
        Assert.Equal(["email_per_ip", "sign_in_lock", "password_min_length", "breached_password_check"], SecuritySettings.Changed(before, after));
        Assert.False(after.Limits[AuthLimitNames.SignInPerIp].IsDefault);
    }

    public void Dispose()
    {
        _meters.Dispose();
        _database.Dispose();
    }

    private static IPAddress Address(int i) => new([10, (byte)(i >> 16), (byte)(i >> 8), (byte)i]);

    private AuthLimiter Limiter(TimeProvider clock, int perIp, int perEmail, int maxKeys = 100_000, bool enabled = true)
    {
        var options = Options.Create(new AuthOptions
        {
            Limits =
            {
                Enabled = enabled,
                MaxTrackedKeys = maxKeys,
                AccountRecoveryPerIp = new AuthOptions.LimitSetting { Max = perIp, Window = TimeSpan.FromHours(1) },
                AccountRecoveryPerEmail = new AuthOptions.LimitSetting { Max = perEmail, Window = TimeSpan.FromHours(1) },
            },
        });
        var cache = new SecuritySettingsCache(_database, options, clock, NullLogger<SecuritySettingsCache>.Instance);
        return new AuthLimiter(options, cache, clock, new AuthMetrics(_meters), NullLogger<AuthLimiter>.Instance);
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            lock (_meters)
            {
                _meters.Add(meter);
            }

            return meter;
        }

        public void Dispose() => _meters.ForEach(m => m.Dispose());
    }
}
