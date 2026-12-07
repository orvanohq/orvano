namespace Orvano.IntegrationTests;

/// <summary><c>Api:PublicUrl</c> and <c>Auth:AccountEmails:PasswordResetLifetime</c> are checked at startup (spec 0024, AC-1, AC-20).</summary>
public sealed class PublicUrlStartupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Theory]
    [InlineData("Api:PublicUrl", "")]
    [InlineData("Api:PublicUrl", "http://orvano.example.com")]
    [InlineData("Api:PublicUrl", "https://orvano.example.com/console")]
    [InlineData("Auth:AccountEmails:PasswordResetLifetime", "00:04:00")]
    [InlineData("Auth:AccountEmails:PasswordResetLifetime", "1.00:01:00")]
    public async Task A_missing_or_bad_setting_stops_startup_and_names_the_setting(string setting, string value)
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { [setting] = value });
        var failure = host.StartupValidationFailure();
        Assert.NotNull(failure);
        Assert.Contains(setting, failure.Message, StringComparison.Ordinal);
        if (setting == "Api:PublicUrl")
        {
            Assert.Contains("ORVANO_PUBLIC_URL", failure.Message, StringComparison.Ordinal);
        }
    }
}
