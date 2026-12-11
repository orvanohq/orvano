using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.Unsubscribe;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>A project for the email sending tests of spec 0054: its ID and a server key with the auth and email scopes.</summary>
public sealed record EmailProject(string Id, string Key);

/// <summary>Helpers for the email sending and topic tests (spec 0054).</summary>
public static partial class EmailSendTestSupport
{
    /// <summary>The scopes the tests' key holds: users and email, read and write.</summary>
    public static readonly string[] Scopes = [ApiScopes.AuthRead, ApiScopes.AuthWrite, ApiScopes.EmailRead, ApiScopes.EmailWrite];

    /// <summary>A project named <paramref name="name"/> with a key, and the instance's SMTP pointed at <paramref name="mailpit"/> when given.</summary>
    public static async Task<EmailProject> EmailProjectAsync(this HttpClient client, TestSession admin, MailpitContainer? mailpit, CancellationToken cancellationToken,
        string name = "Store")
    {
        var project = await client.CreateProjectIdAsync(admin, name, cancellationToken);
        var (_, key) = await client.CreateKeyAsync(admin, project, cancellationToken, Scopes);
        if (mailpit is not null)
        {
            await client.SaveSmtpAsync(admin, PlainSettings(mailpit), cancellationToken);
        }

        return new EmailProject(project, key);
    }

    /// <summary>A key request in the project.</summary>
    public static HttpRequestMessage Key(this EmailProject project, HttpMethod method, string path, object? json = null) =>
        WithKey(method, path, project.Key, project.Id, json);

    /// <summary>Creates a user with a fresh address and answers (ID, email).</summary>
    public static async Task<(string Id, string Email)> NewUserAsync(this HttpClient client, EmailProject project, CancellationToken cancellationToken)
    {
        var email = EmailLinkTestSupport.NewEmail();
        var id = await client.CreateUserIdAsync(project.Key, project.Id, cancellationToken, email);
        return (id, email);
    }

    /// <summary>Creates a topic with a key and answers its body.</summary>
    public static async Task<JsonElement> CreateTopicAsync(this HttpClient client, EmailProject project, string key, CancellationToken cancellationToken,
        bool selfService = true, string? name = null) =>
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/topics",
            new { key, name = name ?? $"The {key}", description = "Now and then.", self_service = selfService }), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>Subscribes a user to a topic with the key.</summary>
    public static async Task AddSubscriberAsync(this HttpClient client, EmailProject project, string topic, string user, CancellationToken cancellationToken) =>
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Post, $"/v1/topics/{topic}/subscribers", new { user_id = user }), cancellationToken),
            HttpStatusCode.OK, cancellationToken);

    /// <summary>Sends with the key and answers the created send.</summary>
    public static async Task<JsonElement> SendEmailAsync(this HttpClient client, EmailProject project, object body, CancellationToken cancellationToken) =>
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/emails", body), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>Reads a send with the key.</summary>
    public static async Task<JsonElement> GetSendAsync(this HttpClient client, EmailProject project, string send, CancellationToken cancellationToken) =>
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, $"/v1/emails/{send}"), cancellationToken), HttpStatusCode.OK, cancellationToken);

    /// <summary>
    /// Runs job rounds until no email job is due at <paramref name="now"/> (the fan out queues the sends, and a round
    /// runs at most four sends at once).
    /// </summary>
    public static async Task DrainEmailAsync(this OrvanoAppFactory host, string owner, CancellationToken cancellationToken, DateTimeOffset? now = null)
    {
        for (var round = 0; round < 200; round++)
        {
            var due = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind LIKE 'email.%' AND state = 'queued' AND run_at <= $1",
                cancellationToken, now ?? DateTimeOffset.UtcNow.AddSeconds(1));
            if (due == 0)
            {
                return;
            }

            await host.Jobs().RunJobsOnceAsync(cancellationToken);
        }

        throw new Xunit.Sdk.XunitException("Email jobs were still due after 200 rounds.");
    }

    /// <summary>The unsubscribe token the host would mail to <paramref name="user"/> for <paramref name="topic"/>.</summary>
    public static string UnsubscribeTokenFor(this OrvanoAppFactory host, string project, string topic, string user) =>
        UnsubscribeToken.Create(host.Services.GetRequiredService<IKeyedHash>(),
            new UnsubscribeTarget(ProjectId.Parse(project, null), EmailTopicId.Parse(topic, null), UserId.Parse(user, null)));

    /// <summary>The unsubscribe token in a topic email's text footer.</summary>
    public static string UnsubscribeTokenOf(string text)
    {
        var match = TokenPattern().Match(text);
        Assert.True(match.Success, "The email holds no unsubscribe link.");
        return match.Groups[1].Value;
    }

    [GeneratedRegex("/console/unsubscribe/#token=([A-Za-z0-9_-]{107})")]
    private static partial Regex TokenPattern();
}
