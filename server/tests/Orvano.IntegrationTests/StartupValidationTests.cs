using Microsoft.Extensions.Options;

namespace Orvano.IntegrationTests;

/// <summary>
/// <c>orvano</c> starts without Postgres, but fails at startup when a required setting is missing or
/// malformed, and the error names the setting (spec 0002, AC-3, AC-8).
/// </summary>
public sealed class StartupValidationTests
{
    // Never contacted: startup opens no database connection.
    private const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=orvano;Username=orvano;Password=unused";

    [Fact]
    public async Task Host_starts_without_reaching_postgres()
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase);

        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/healthz", TestContext.Current.CancellationToken);

        Assert.True(response.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not a connection string")]
    public async Task Missing_or_malformed_connection_string_fails_startup_naming_the_setting(string? connectionString)
    {
        await using var factory = new OrvanoAppFactory(connectionString);

        var failure = AssertStartupFails(factory);

        Assert.Contains("ConnectionStrings:orvano", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not a url")]
    [InlineData("https://orvano-executor:8080")]
    public async Task Missing_or_malformed_executor_address_fails_startup_naming_the_setting(string? baseUrl)
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase, baseUrl);

        var failure = AssertStartupFails(factory);

        Assert.Contains("Executor:BaseUrl", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("too-short-0123456789")]
    [InlineData("has a space 0123456789abcdefghijklmnop")]
    public async Task Missing_or_short_executor_token_fails_startup_naming_the_setting(string token)
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase, settings: new Dictionary<string, string> { ["Executor:Token"] = token });

        var failure = AssertStartupFails(factory);

        Assert.Contains("Executor:Token", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token.Length > 0 ? token : "\u0000", failure.Message, StringComparison.Ordinal);
    }

    private static OptionsValidationException AssertStartupFails(OrvanoAppFactory factory) =>
        factory.StartupValidationFailure()
        ?? throw new Xunit.Sdk.XunitException($"Expected startup to fail with an options validation error. Logged:{Environment.NewLine}{factory.Logs.AllText}");
}
