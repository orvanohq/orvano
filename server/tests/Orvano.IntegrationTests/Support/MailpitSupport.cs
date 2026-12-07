using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Email.Smtp;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// A Mailpit mail catcher in Testcontainers (spec 0017): SMTP on 1025, its HTTP API on 8025. The tag matches the
/// AppHost's. Options go in as Mailpit's own <c>MP_</c> environment variables.
/// </summary>
public sealed class MailpitContainer : IAsyncDisposable
{
    public const string Image = "axllent/mailpit:v1.34.1";

    private readonly IContainer _container;

    private MailpitContainer(IContainer container)
    {
        _container = container;
        Client = new MailpitClient(new Uri($"http://{container.Hostname}:{container.GetMappedPublicPort(8025)}"));
    }

    public string Host => _container.Hostname;

    public int SmtpPort => _container.GetMappedPublicPort(1025);

    public MailpitClient Client { get; }

    /// <summary>
    /// Starts one. <c>MP_SMTP_AUTH</c> (<c>user:password</c>) makes it require sign in and STARTTLS (with
    /// <c>MP_SMTP_TLS_CERT</c> and <c>MP_SMTP_TLS_KEY</c> set to <c>sans:localhost</c> for a throwaway certificate);
    /// <c>MP_SMTP_ALLOWED_RECIPIENTS</c> refuses other recipients with a <c>550</c>.
    /// </summary>
    public static async Task<MailpitContainer> StartAsync(IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default)
    {
        var builder = new ContainerBuilder(Image)
            .WithPortBinding(1025, true)
            .WithPortBinding(8025, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8025).ForPath("/livez")));
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            builder = builder.WithEnvironment(key, value);
        }

        var container = builder.Build();
        await container.StartAsync(cancellationToken);
        return new MailpitContainer(container);
    }

    /// <summary>A Mailpit that signs in <c>user</c> with <paramref name="password"/> and requires STARTTLS with a self signed certificate.</summary>
    public static Task<MailpitContainer> StartWithAuthAsync(string password, CancellationToken cancellationToken) =>
        StartAsync(new Dictionary<string, string>
        {
            ["MP_SMTP_AUTH"] = $"user:{password}",
            ["MP_SMTP_TLS_CERT"] = "sans:localhost",
            ["MP_SMTP_TLS_KEY"] = "sans:localhost",
        }, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _container.DisposeAsync();
    }
}

/// <summary>One plain Mailpit (no sign in, no TLS) shared by a test class. Tests clear it with <see cref="MailpitClient.ClearAsync"/>.</summary>
public sealed class MailpitFixture : IAsyncLifetime
{
    public MailpitContainer Mailpit { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Mailpit = await MailpitContainer.StartAsync();

    public async ValueTask DisposeAsync() => await Mailpit.DisposeAsync();
}

/// <summary>Reads what a Mailpit caught, through its HTTP API.</summary>
public sealed class MailpitClient(Uri baseAddress) : IDisposable
{
    private readonly HttpClient _http = new() { BaseAddress = baseAddress };

    /// <summary>The summaries of every caught message, newest first.</summary>
    public async Task<IReadOnlyList<JsonElement>> MessagesAsync(CancellationToken cancellationToken)
    {
        var list = await _http.GetFromJsonAsync<JsonElement>("/api/v1/messages?limit=500", cancellationToken);
        return [.. list.GetProperty("messages").EnumerateArray().Select(m => m.Clone())];
    }

    /// <summary>One message in full: <c>Subject</c>, <c>From</c>, <c>To</c>, <c>Text</c>, <c>HTML</c>, <c>MessageID</c>.</summary>
    public async Task<JsonElement> MessageAsync(string id, CancellationToken cancellationToken) =>
        await _http.GetFromJsonAsync<JsonElement>($"/api/v1/message/{id}", cancellationToken);

    /// <summary>A message's headers, each a list of values.</summary>
    public async Task<JsonElement> HeadersAsync(string id, CancellationToken cancellationToken) =>
        await _http.GetFromJsonAsync<JsonElement>($"/api/v1/message/{id}/headers", cancellationToken);

    /// <summary>The raw source of a message, for its MIME structure.</summary>
    public async Task<string> RawAsync(string id, CancellationToken cancellationToken) =>
        await _http.GetStringAsync($"/api/v1/message/{id}/raw", cancellationToken);

    /// <summary>The newest message to <paramref name="to"/> in full; waits a little, since Mailpit stores after it answers.</summary>
    public async Task<JsonElement> SingleToAsync(string to, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 50; i++)
        {
            var found = (await MessagesAsync(cancellationToken))
                .Where(m => m.GetProperty("To").EnumerateArray().Any(a => string.Equals(a.GetProperty("Address").GetString(), to, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (found.Count > 0)
            {
                Assert.Single(found);
                return await MessageAsync(found[0].GetProperty("ID").GetString()!, cancellationToken);
            }

            await Task.Delay(100, cancellationToken);
        }

        throw new Xunit.Sdk.XunitException($"Mailpit caught no message to {to}.");
    }

    /// <summary>The newest message to <paramref name="to"/> in full, once at least <paramref name="count"/> went there.</summary>
    public async Task<JsonElement> NewestToAsync(string to, int count, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 50; i++)
        {
            var found = (await MessagesAsync(cancellationToken))
                .Where(m => m.GetProperty("To").EnumerateArray().Any(a => string.Equals(a.GetProperty("Address").GetString(), to, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (found.Count >= count)
            {
                return await MessageAsync(found[0].GetProperty("ID").GetString()!, cancellationToken);
            }

            await Task.Delay(100, cancellationToken);
        }

        throw new Xunit.Sdk.XunitException($"Mailpit caught fewer than {count} messages to {to}.");
    }

    /// <summary>How many messages went to <paramref name="to"/>.</summary>
    public async Task<int> CountToAsync(string to, CancellationToken cancellationToken) =>
        (await MessagesAsync(cancellationToken)).Count(m => m.GetProperty("To").EnumerateArray().Any(a => string.Equals(a.GetProperty("Address").GetString(), to, StringComparison.OrdinalIgnoreCase)));

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.DeleteAsync("/api/v1/messages", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Helpers for the email tests (spec 0017).</summary>
public static class EmailTestSupport
{
    /// <summary>
    /// Trusts a self signed SMTP server certificate whose name matches, as Mailpit's throwaway one: only the chain may
    /// fail, never the name.
    /// </summary>
    public static void TrustAnyCertificate(IServiceCollection services) =>
        services.AddSingleton(new SmtpCertificateTrust
        {
            Callback = (_, certificate, _, errors) => certificate is not null && (errors & ~System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) == System.Net.Security.SslPolicyErrors.None,
        });

    /// <summary>Settings pointing at a plain Mailpit: security none, no credentials.</summary>
    public static object PlainSettings(MailpitContainer mailpit, string from = "auth@orvano.example.com", string? fromName = "Orvano") =>
        new { host = mailpit.Host, port = mailpit.SmtpPort, security = "none", from_address = from, from_name = fromName };

    /// <summary>Saves SMTP settings as <paramref name="admin"/> and answers the body.</summary>
    public static async Task<JsonElement> SaveSmtpAsync(this HttpClient client, TestSession admin, object settings, CancellationToken cancellationToken) =>
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", admin, settings), cancellationToken), HttpStatusCode.OK, cancellationToken);

    /// <summary>Sends the SMTP test email as <paramref name="admin"/>.</summary>
    public static Task<HttpResponseMessage> TestSmtpAsync(this HttpClient client, TestSession admin, string to, CancellationToken cancellationToken) =>
        client.SendAsync(Request(HttpMethod.Post, "/v1/email/smtp/test", admin, new { to }), cancellationToken);

    /// <summary>
    /// Queues one auth email through <see cref="IAuthEmails"/> in a transaction of its own, then commits it (through
    /// <see cref="ChangeCommitter"/>, as a caller would) or rolls it back.
    /// </summary>
    public static async Task<EmailId> QueueAuthEmailAsync(this OrvanoAppFactory host, AuthEmailRequest request, CancellationToken cancellationToken, bool commit = true)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var id = await scope.ServiceProvider.GetRequiredService<IAuthEmails>().QueueAsync(connection, transaction, request, cancellationToken);
        if (commit)
        {
            await scope.ServiceProvider.GetRequiredService<ChangeCommitter>().CommitAsync(transaction, cancellationToken);
        }
        else
        {
            await transaction.RollbackAsync(cancellationToken);
        }

        return id;
    }

    /// <summary>Queues an account email through <c>IAccountEmails</c> in its own transaction, committed or rolled back (spec 0024).</summary>
    public static async Task<EmailId> QueueAccountEmailAsync(this OrvanoAppFactory host, AccountEmailRequest request, CancellationToken cancellationToken, bool commit = true)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var id = await scope.ServiceProvider.GetRequiredService<IAccountEmails>().QueueAsync(connection, transaction, request, cancellationToken);
        if (commit)
        {
            await scope.ServiceProvider.GetRequiredService<ChangeCommitter>().CommitAsync(transaction, cancellationToken);
        }
        else
        {
            await transaction.RollbackAsync(cancellationToken);
        }

        return id;
    }

    /// <summary>A password reset account email for a made up account.</summary>
    public static AccountEmailRequest ResetEmail(string to, string link, DateTimeOffset expiresAt, string organization = "Acme") =>
        new(AccountEmailKind.PasswordReset, to, link, expiresAt, organization, AccountId.New(), null, null, null);

    /// <summary>An invitation account email for a made up invitation.</summary>
    public static AccountEmailRequest InviteEmail(string to, string link, DateTimeOffset expiresAt, string? role = "developer", string? inviter = "Grace Hopper") =>
        new(AccountEmailKind.Invitation, to, link, expiresAt, "Acme", null, InvitationId.New(), inviter, role);

    /// <summary>A link request of <paramref name="kind"/> (any kind but the passcode).</summary>
    public static AuthEmailRequest LinkEmail(string project, AuthEmailKind kind, string to, string link, DateTimeOffset expiresAt, string? user = null) =>
        new(ProjectId.Parse(project, null), kind, to, user is null ? null : UserId.Parse(user, null), link, null, expiresAt);

    /// <summary>A passcode request.</summary>
    public static AuthEmailRequest CodeEmail(string project, string to, string code, DateTimeOffset expiresAt) =>
        new(ProjectId.Parse(project, null), AuthEmailKind.Passcode, to, null, null, code, expiresAt);

    /// <summary>A loopback port nothing listens on.</summary>
    public static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Lists the project's email records as <paramref name="session"/>.</summary>
    public static async Task<JsonElement> ListEmailsAsync(this HttpClient client, TestSession session, string project, CancellationToken cancellationToken, string query = "") =>
        await JsonAsync(await client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, "/v1/email/messages" + query, session, project), cancellationToken), HttpStatusCode.OK, cancellationToken);
}
