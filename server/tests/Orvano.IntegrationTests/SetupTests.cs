using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orvano.Modules.Auth.Setup;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The setup status, the setup token and the claim (spec 0010, AC-1, AC-2, AC-3).</summary>
public sealed partial class SetupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_status_answers_claimed_false_then_true_and_ignores_a_stale_cookie()
    {
        await using var factory = await Start();
        await factory.WaitForSetupAsync();
        using var client = factory.Client();
        var stale = new TestSession(new string('A', 43), "x", default);

        var before = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/setup", stale), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("""{"claimed":false}""", before.GetRawText());

        await factory.ClaimAsync(Cancel);

        using var after = await client.SendAsync(Request(HttpMethod.Get, "/v1/setup", stale), Cancel);
        Assert.Equal("""{"claimed":true}""", (await JsonAsync(after, HttpStatusCode.OK, Cancel)).GetRawText());
    }

    [Fact]
    public async Task Each_start_logs_one_new_token_and_none_once_claimed()
    {
        var owner = await postgres.CreateDatabaseAsync();
        string first;
        await using (var one = await new OrvanoAppFactory(owner).StartAsync(Cancel))
        {
            await one.WaitForSetupAsync();
            first = TokenLine(one);
        }

        await using var two = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        await two.WaitForSetupAsync();
        var second = TokenLine(two);
        Assert.NotEqual(first, second);

        // The logged token claims the instance; the next start logs no token line.
        using var client = two.Client();
        using (var claim = await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(token: second), Cancel))
        {
            Assert.Equal(HttpStatusCode.Created, claim.StatusCode);
        }

        await using var three = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        await three.WaitForSetupAsync();
        Assert.Equal(SetupTokenState.Claimed, three.Services.GetRequiredService<SetupTokenHolder>().State);
        Assert.DoesNotContain(three.Logs.Entries, e => e.Message.Contains("setup token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pinned_token_is_used_and_never_logged_and_an_empty_one_counts_as_unset()
    {
        await using (var pinned = await Start())
        {
            await pinned.WaitForSetupAsync();
            var line = Assert.Single(pinned.Logs.Entries, e => e.Message.Contains("setup token", StringComparison.Ordinal));
            Assert.Equal(LogLevel.Warning, line.Level);
            Assert.Contains("Auth:SetupToken", line.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(SetupTokenFormat.Normalize(SetupToken), pinned.Logs.AllText.Replace("-", "", StringComparison.Ordinal), StringComparison.Ordinal);
        }

        await using var empty = await new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { ["Auth:SetupToken"] = "   " }).StartAsync(Cancel);
        await empty.WaitForSetupAsync();
        Assert.Matches(TokenPattern(), TokenLine(empty));
    }

    [Theory]
    [InlineData("7QK2M4XR9D0BZT6W3HN")]                          // too short
    [InlineData("7QK2-M4XR-9D0B-ZT6W-3HNP-8VGS-1CJE-5FYU")]      // U is not in the alphabet
    public async Task A_bad_pinned_token_stops_startup_naming_the_setting_but_not_the_value(string token)
    {
        await using var factory = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { ["Auth:SetupToken"] = token });

        var failure = factory.StartupValidationFailure();

        Assert.NotNull(failure);
        Assert.Contains("Auth:SetupToken", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_typed_token_ignores_case_spaces_and_dashes_and_reads_o_as_zero_and_l_as_one()
    {
        await using var factory = await Start();
        await factory.WaitForSetupAsync();
        using var client = factory.Client();
        var typed = SetupToken.ToLowerInvariant().Replace('-', ' ').Replace('0', 'o').Replace('1', 'l');

        using var response = await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(token: typed), Cancel);

        var session = await SessionFromAsync(response, HttpStatusCode.Created, Cancel);
        Assert.Equal("/v1/account/session", response.Headers.Location?.ToString());
        Assert.Equal(Email.Trim(), session.Body.GetProperty("account").GetProperty("email").GetString());
    }

    [Fact]
    public async Task A_wrong_token_and_a_second_claim_create_nothing()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Start(owner);
        await factory.WaitForSetupAsync();
        using var client = factory.Client();

        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(token: "7QK2-M4XR-9D0B-ZT6W-3HNP-8VGS-1CJE-5FYB"), Cancel), HttpStatusCode.Forbidden, "setup.token_invalid");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts", Cancel));

        await factory.ClaimAsync(Cancel);
        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(email: "other@orvano.example.com"), Cancel), HttpStatusCode.Conflict, "setup.already_claimed");
        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(token: "7QK2-M4XR-9D0B-ZT6W-3HNP-8VGS-1CJE-5FYB"), Cancel), HttpStatusCode.Conflict, "setup.already_claimed");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts", Cancel));
    }

    [Fact]
    public async Task The_form_rules_are_checked_field_by_field()
    {
        await using var factory = await Start();
        await factory.WaitForSetupAsync();
        using var client = factory.Client();

        var problem = await ApiTestHost.ProblemAsync(
            await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(email: "no-at-sign", password: "short", name: "Ada\u0001", organization: new string('o', 64)), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.True(problem.GetProperty("errors").GetArrayLength() == 4, problem.GetRawText());
        Assert.Equal(["email", "name", "organization_name", "password"], problem.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()).Order());
    }

    [Fact]
    public async Task A_claim_before_the_announcer_has_checked_answers_service_unavailable()
    {
        await using var factory = await Start(configure: services => services.Remove(services.Single(d => d.ImplementationType == typeof(SetupAnnouncer))));
        using var client = factory.Client();

        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(), Cancel), HttpStatusCode.ServiceUnavailable, "service.unavailable");
    }

    [Fact]
    public async Task Twenty_parallel_claims_make_exactly_one_account()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Start(owner, new Dictionary<string, string> { ["Auth:Password:MaxConcurrentHashes"] = "4" });
        await factory.WaitForSetupAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            using var client = factory.Client();
            using var response = await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(email: $"admin{i}@orvano.example.com"), Cancel);
            return response.StatusCode;
        }));

        Assert.Single(answers, s => s == HttpStatusCode.Created);
        Assert.Equal(19, answers.Count(s => s == HttpStatusCode.Conflict));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.instance", Cancel));
    }

    [Fact]
    public async Task A_dry_run_claim_lists_both_events_keeps_the_token_and_sets_no_cookie()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Start(owner);
        await factory.WaitForSetupAsync();
        using var client = factory.Client();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/setup/claim") { Content = JsonContent.Create(ClaimBody()) };
        request.Headers.Add("Orvano-Dry-Run", "true");

        using var response = await client.SendAsync(request, Cancel);

        var envelope = await JsonAsync(response, HttpStatusCode.OK, Cancel);
        Assert.Null(SetCookie(response));
        Assert.Equal(201, envelope.GetProperty("status").GetInt32());
        Assert.Equal(["instance.claimed", "account.signed_in"], envelope.GetProperty("effects").GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, envelope.GetProperty("result").GetProperty("csrf_token").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel));
        Assert.Equal(SetupTokenState.Token, factory.Services.GetRequiredService<SetupTokenHolder>().State);

        await factory.ClaimAsync(Cancel);
    }

    private async Task<OrvanoAppFactory> Start(string? owner = null, IReadOnlyDictionary<string, string>? more = null, Action<IServiceCollection>? configure = null) =>
        await ApiTestHost.Create(owner ?? await postgres.CreateDatabaseAsync(), Settings(more), configure).StartAsync(Cancel);

    private static string TokenLine(OrvanoAppFactory factory)
    {
        var line = Assert.Single(factory.Logs.Entries, e => e.Message.Contains("setup token", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("/console/setup/", line.Message, StringComparison.Ordinal);
        return TokenPattern().Match(line.Message).Value;
    }

    [GeneratedRegex("[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){7}")]
    private static partial Regex TokenPattern();
}
