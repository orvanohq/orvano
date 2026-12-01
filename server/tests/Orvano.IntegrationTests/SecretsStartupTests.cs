using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.SecretsTestHelpers;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The master key settings and the startup check against the stored data keys (spec 0009, AC-5, AC-6).</summary>
public sealed class SecretsStartupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("orvano-keys-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // ---- AC-5 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task No_master_key_stops_startup_naming_the_setting()
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase, settings: new Dictionary<string, string> { ["Secrets:MasterKey"] = "" });

        Assert.Contains("Secrets:MasterKey is missing", Failure(factory), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Both_a_key_and_a_key_file_stop_startup()
    {
        var key = OrvanoAppFactory.NewMasterKey();
        var file = WriteKeyFile(OrvanoAppFactory.NewMasterKey());
        await using var factory = new OrvanoAppFactory(UnreachableDatabase, settings: new Dictionary<string, string> { ["Secrets:MasterKey"] = key, ["Secrets:MasterKeyFile"] = file });

        var failure = Failure(factory);

        Assert.Contains("Both Secrets:MasterKey and Secrets:MasterKeyFile are set", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(key, factory.Logs.AllText, StringComparison.Ordinal);
    }

    public static TheoryData<string> NotThirtyTwoBytes =>
    [
        "not-base64-at-all-but-a-secret-looking-text!",
        Convert.ToBase64String(new byte[31].Select((_, i) => (byte)(i + 1)).ToArray()),
        Convert.ToBase64String(new byte[33].Select((_, i) => (byte)(i + 1)).ToArray()),
        Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray()).TrimEnd('='),
    ];

    [Theory]
    [MemberData(nameof(NotThirtyTwoBytes))]
    public async Task A_key_that_is_not_base64_of_32_bytes_stops_startup_without_showing_it(string key)
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase, settings: new Dictionary<string, string> { ["Secrets:MasterKey"] = key });

        var failure = Failure(factory);

        Assert.Contains("Secrets:MasterKey is not base64 of exactly 32 bytes", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(key, failure, StringComparison.Ordinal);
        Assert.DoesNotContain(key, factory.Logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_of_32_equal_bytes_stops_startup()
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase, settings: new Dictionary<string, string> { ["Secrets:MasterKey"] = Convert.ToBase64String(new byte[32]) });

        Assert.Contains("Secrets:MasterKey is not a random key", Failure(factory), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_unreadable_or_empty_key_file_stops_startup_naming_the_setting_and_path()
    {
        var missing = Path.Combine(_folder, "missing.key");
        var empty = WriteKeyFile("  \n");
        var cases = new List<(string File, string Expected)> { (missing, "does not exist"), (empty, "is empty") };
        if (!OperatingSystem.IsWindows())
        {
            var unreadable = WriteKeyFile(OrvanoAppFactory.NewMasterKey());
            File.SetUnixFileMode(unreadable, UnixFileMode.None);
            cases.Add((unreadable, "cannot be read"));
        }

        foreach (var (file, expected) in cases)
        {
            await using var factory = new OrvanoAppFactory(UnreachableDatabase, settings: new Dictionary<string, string> { ["Secrets:MasterKey"] = "", ["Secrets:MasterKeyFile"] = file });

            var failure = Failure(factory);

            Assert.Contains($"Secrets:MasterKeyFile ({file})", failure, StringComparison.Ordinal);
            Assert.Contains(expected, failure, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_previous_key_equal_to_the_current_key_stops_startup()
    {
        var key = OrvanoAppFactory.NewMasterKey();
        await using var factory = new OrvanoAppFactory(UnreachableDatabase, settings: Keys(key, previous: key));

        var failure = Failure(factory);

        Assert.Contains("Secrets:PreviousMasterKeys is the current master key", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(key, factory.Logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task More_than_8_previous_keys_stop_startup_and_8_are_allowed()
    {
        var eight = string.Join(",", Enumerable.Range(0, 8).Select(_ => OrvanoAppFactory.NewMasterKey()));
        await using var nine = new OrvanoAppFactory(UnreachableDatabase, settings: Keys(OrvanoAppFactory.NewMasterKey(), previous: eight + "," + OrvanoAppFactory.NewMasterKey()));
        await using var allowed = new OrvanoAppFactory(UnreachableDatabase, settings: Keys(OrvanoAppFactory.NewMasterKey(), previous: eight + "," + eight.Split(',')[0]));

        Assert.Contains("give 9 previous master keys. At most 8 are allowed", Failure(nine), StringComparison.Ordinal);
        Assert.Null(allowed.StartupValidationFailure());
    }

    [Theory]
    [InlineData("01:00:01")]
    [InlineData("-00:00:01")]
    public async Task A_cache_ttl_outside_0_to_1_hour_stops_startup(string ttl)
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase, settings: new Dictionary<string, string> { ["Secrets:DataKeyCacheTtl"] = ttl });

        Assert.Contains("Secrets:DataKeyCacheTtl must be between 00:00:00 and 01:00:00", Failure(factory), StringComparison.Ordinal);
    }

    // covers: AC-5 (spec "Configuration required"): the rewrap batch size is 1 to 1,000.
    [Theory]
    [InlineData("0")]
    [InlineData("1001")]
    public async Task A_rewrap_batch_size_outside_1_to_1000_stops_startup(string size)
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase, settings: new Dictionary<string, string> { ["Secrets:RewrapBatchSize"] = size });

        Assert.Contains("Secrets:RewrapBatchSize must be between 1 and 1000", Failure(factory), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_file_and_a_previous_keys_file_are_read_and_trimmed()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var old = OrvanoAppFactory.NewMasterKey();
        var settings = new Dictionary<string, string>
        {
            ["Secrets:MasterKey"] = "",
            ["Secrets:MasterKeyFile"] = WriteKeyFile("\n  " + OrvanoAppFactory.NewMasterKey() + "  \n"),
            ["Secrets:PreviousMasterKeysFile"] = WriteKeyFile($"\n{old}\n\n  {old}  \n"),
        };
        await using var factory = await Create(owner, settings).StartAsync(Cancel);

        var ring = factory.Services.GetRequiredService<MasterKeyring>();
        Assert.Equal([MasterKeyMaterial.IdOf(Convert.FromBase64String(old))], ring.PreviousIds);
        Assert.Equal(Value, await factory.UnprotectAsync(SecretScope.Instance, await factory.ProtectAsync(SecretScope.Instance, Value)));
    }

    // ---- AC-6 ------------------------------------------------------------------------------------------------

    private const string Value = "an-smtp-password";

    [Fact]
    public async Task A_data_key_wrapped_by_a_missing_master_key_stops_startup_naming_its_id_and_count()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var a = OrvanoAppFactory.NewMasterKey();
        var b = OrvanoAppFactory.NewMasterKey();
        await using (var first = await Create(owner, Keys(a)).StartAsync(Cancel))
        {
            await first.ProtectAsync(SecretScope.Instance, Value);
            await first.ProtectAsync(SecretScope.ForProject(ProjectId.New()), Value);
        }

        await using var second = Create(owner, Keys(b));
        var readiness = second.Services.GetRequiredService<DatabaseReadiness>();
        await second.WaitForStopAsync(Cancel);

        var aId = MasterKeyMaterial.IdOf(Convert.FromBase64String(a));
        var fatal = Assert.Single(second.Logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.Equal($"2 data keys are wrapped by master key {aId}, which is not in Secrets:MasterKey or Secrets:PreviousMasterKeys. Put that key back and start again. Without it those secrets cannot be read.", fatal.Exception?.Message);
        Assert.False(readiness.IsReady);
        Assert.DoesNotContain(a, second.Logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain(b, second.Logs.AllText, StringComparison.Ordinal);
        Environment.ExitCode = 0;
    }

    [Fact]
    public async Task An_empty_database_starts_with_any_valid_key_and_logs_where_the_keys_stand()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Create(owner, Keys(OrvanoAppFactory.NewMasterKey())).StartAsync(Cancel);

        var id = factory.Services.GetRequiredService<MasterKeyring>().CurrentId;
        Assert.Contains(factory.Logs.Entries, e => e.Level == LogLevel.Information && e.Message == $"Secrets: current master key {id}, 0 data keys; previous master keys: none");
    }

    [Fact]
    public async Task A_protect_call_before_the_ready_signal_throws_and_writes_nothing()
    {
        var owner = await postgres.CreateDatabaseAsync();

        // Holding the startup lock keeps the host from becoming ready.
        await using var gate = new Npgsql.NpgsqlConnection(owner);
        await gate.OpenAsync(Cancel);
        await using (var take = new Npgsql.NpgsqlCommand($"SELECT pg_advisory_lock({DatabaseBootstrapService.LockKey})", gate))
        {
            await take.ExecuteNonQueryAsync(Cancel);
        }

        await using var factory = Create(owner, Keys(OrvanoAppFactory.NewMasterKey()));
        await Assert.ThrowsAsync<DatabaseNotReadyException>(() => factory.ProtectAsync(SecretScope.Instance, Value));
        await Assert.ThrowsAsync<DatabaseNotReadyException>(() => factory.UnprotectAsync(SecretScope.Instance, new byte[46]));

        await using (var release = new Npgsql.NpgsqlCommand($"SELECT pg_advisory_unlock({DatabaseBootstrapService.LockKey})", gate))
        {
            await release.ExecuteNonQueryAsync(Cancel);
        }

        await factory.StartAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM core.data_keys", Cancel));
    }

    private string WriteKeyFile(string text)
    {
        var path = Path.Combine(_folder, $"{Guid.NewGuid():N}.key");
        File.WriteAllText(path, text);
        return path;
    }

    private static string Failure(OrvanoAppFactory factory)
    {
        var failure = factory.StartupValidationFailure()
            ?? throw new Xunit.Sdk.XunitException($"Expected startup to fail with an options validation error. Logged:{Environment.NewLine}{factory.Logs.AllText}");
        Assert.IsType<OptionsValidationException>(failure);
        return failure.Message;
    }
}
