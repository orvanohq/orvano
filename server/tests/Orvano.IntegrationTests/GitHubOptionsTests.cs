namespace Orvano.IntegrationTests;

/// <summary>
/// The <c>GitHub:</c> and <c>Functions:GitHub:</c> settings are checked at startup, and a bad one stops the host
/// naming the setting (spec 0066, AC-1 and "Configuration required").
/// </summary>
public sealed class GitHubOptionsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Theory]
    [InlineData("GitHub:ApiUrl", "http://api.github.com")]
    [InlineData("GitHub:ApiUrl", "https://api.github.com/v3")]
    [InlineData("GitHub:ApiUrl", "https://user:pass@api.github.com")]
    [InlineData("GitHub:WebUrl", "https://github.com/?x=1")]
    [InlineData("GitHub:WebUrl", "not a url")]
    [InlineData("GitHub:CodeloadHost", "https://codeload.github.com")]
    [InlineData("GitHub:CodeloadHost", "codeload.github.com/path")]
    [InlineData("GitHub:AllowLocal", "true")]
    [InlineData("GitHub:MaxWebhookKb", "63")]
    [InlineData("GitHub:MaxWebhookKb", "25601")]
    [InlineData("GitHub:WebhookRateLimit", "9")]
    [InlineData("GitHub:CallbackRateLimit", "1001")]
    [InlineData("GitHub:MaxPushAge", "00:59:00")]
    [InlineData("GitHub:MaxPushAge", "8.00:00:00")]
    [InlineData("GitHub:DeliveryRetention", "3.12:00:00")]
    [InlineData("GitHub:DeliveryRetention", "31.00:00:00")]
    [InlineData("GitHub:RequestTimeout", "00:00:04")]
    [InlineData("GitHub:ArchiveTimeout", "00:31:00")]
    [InlineData("Functions:GitHub:MaxArchiveMb", "0")]
    [InlineData("Functions:GitHub:MaxArchiveMb", "1025")]
    [InlineData("Functions:GitHub:MaxArchiveInflatedMb", "255")]
    [InlineData("Functions:GitHub:MaxArchiveInflatedMb", "8193")]
    [InlineData("Functions:GitHub:MaxArchiveEntries", "999")]
    [InlineData("Functions:GitHub:MaxLinksPerPush", "10001")]
    public async Task A_bad_setting_stops_startup_and_names_it(string setting, string value)
    {
        // The test public URL is https://orvano.test, not a loopback one, so GitHub:AllowLocal is refused with it.
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { [setting] = value });
        var failure = host.StartupValidationFailure();
        Assert.NotNull(failure);
        Assert.Contains(setting, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Local_urls_start_with_a_loopback_public_url_and_allow_local()
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string>
        {
            ["Api:PublicUrl"] = "http://localhost:8080",
            ["GitHub:AllowLocal"] = "true",
            ["GitHub:ApiUrl"] = "http://127.0.0.1:9",
            ["GitHub:WebUrl"] = "http://127.0.0.1:9",
            ["GitHub:CodeloadHost"] = "127.0.0.1:9",
        });
        Assert.Null(host.StartupValidationFailure());
    }
}
