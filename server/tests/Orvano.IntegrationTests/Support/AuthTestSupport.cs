using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Modules.Auth.Commands;
using Orvano.Modules.Auth.Setup;

namespace Orvano.IntegrationTests;

/// <summary>A signed in console session as a test holds it: the cookie value and the CSRF token.</summary>
public sealed record TestSession(string Cookie, string Csrf, JsonElement Body)
{
    public string AccountId => Body.GetProperty("account").GetProperty("id").GetString()!;

    public string SessionId => Body.GetProperty("session").GetProperty("id").GetString()!;
}

/// <summary>
/// Helpers for the console sign in tests (spec 0010). The session cookie is <c>Secure</c> and <c>__Host-</c>, which
/// the test handler's cookie container would not send over the test server's plain HTTP, so tests carry it by hand.
/// </summary>
public static class AuthTestSupport
{
    /// <summary>A pinned setup token: 32 Crockford base32 characters, so no test needs to read it from the logs.</summary>
    public const string SetupToken = "7QK2-M4XR-9D0B-ZT6W-3HNP-8VGS-1CJE-5FYA";

    public const string Email = "Admin@Orvano.Example.com";
    public const string Password = "correct horse battery staple";
    public const string Name = "Ada Admin";
    public const string Organization = "Acme Corp";
    public const string CookieName = "__Host-orvano_session";
    public const string CsrfHeader = "Orvano-Csrf";

    /// <summary>The setting that pins <see cref="SetupToken"/>, merged into a host's settings.</summary>
    public static Dictionary<string, string> Settings(IReadOnlyDictionary<string, string>? more = null)
    {
        var settings = new Dictionary<string, string> { ["Auth:SetupToken"] = SetupToken };
        foreach (var (key, value) in more ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        return settings;
    }

    /// <summary>A client that keeps no cookies and follows no redirects: each request sets its own.</summary>
    public static HttpClient Client(this OrvanoAppFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    /// <summary>Waits until the announcer has checked the database at this start.</summary>
    public static async Task WaitForSetupAsync(this OrvanoAppFactory factory)
    {
        var holder = factory.Services.GetRequiredService<SetupTokenHolder>();
        await PipelineTestHost.WaitUntilAsync(() => holder.State != SetupTokenState.Unknown, TimeSpan.FromSeconds(15), "the setup announcer");
    }

    public static object ClaimBody(string? token = SetupToken, string email = Email, string password = Password, string name = Name, string organization = Organization) =>
        new Dictionary<string, object?>
        {
            ["setup_token"] = token,
            ["email"] = email,
            ["name"] = name,
            ["password"] = password,
            ["organization_name"] = organization,
        };

    /// <summary>
    /// Claims the instance and returns the new session. First makes the <c>projects_setup</c> bookmark, which the
    /// running pipeline makes at startup: a new bookmark starts at the head of the log, after any earlier claim.
    /// </summary>
    public static async Task<TestSession> ClaimAsync(this OrvanoAppFactory factory, CancellationToken cancellationToken)
    {
        await factory.WaitForSetupAsync();
        await factory.Consumers().EnsureCursorAsync("projects_setup", cancellationToken);
        using var client = factory.Client();
        using var response = await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(), cancellationToken);
        return await SessionFromAsync(response, HttpStatusCode.Created, cancellationToken);
    }

    /// <summary>Claims the instance, then runs the setup pipeline: the session's account is then the organization's admin member.</summary>
    public static async Task<TestSession> ClaimAsAdminAsync(this OrvanoAppFactory factory, CancellationToken cancellationToken)
    {
        var session = await factory.ClaimAsync(cancellationToken);
        await factory.RunSetupPipelineAsync(cancellationToken);
        return session;
    }

    /// <summary>Signs in and returns the new session.</summary>
    public static async Task<TestSession> SignInAsync(this OrvanoAppFactory factory, CancellationToken cancellationToken, string email = Email, string password = Password)
    {
        using var client = factory.Client();
        using var response = await client.PostAsJsonAsync("/v1/account/sessions", new { email, password }, cancellationToken);
        return await SessionFromAsync(response, HttpStatusCode.Created, cancellationToken);
    }

    /// <summary>Reads the session a <c>201</c> made: the cookie from <c>Set-Cookie</c>, the CSRF token from the body.</summary>
    public static async Task<TestSession> SessionFromAsync(HttpResponseMessage response, HttpStatusCode expected, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {text}");
        var cookie = SetCookie(response) ?? throw new InvalidOperationException("The response set no session cookie.");
        using var json = JsonDocument.Parse(text);
        var body = json.RootElement.Clone();
        return new TestSession(CookieValue(cookie), body.GetProperty("csrf_token").GetString()!, body);
    }

    /// <summary>The session cookie's <c>Set-Cookie</c> line, or <see langword="null"/>.</summary>
    public static string? SetCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values.SingleOrDefault(v => v.StartsWith(CookieName + "=", StringComparison.Ordinal)) : null;

    public static string CookieValue(string setCookie) => setCookie[(CookieName.Length + 1)..setCookie.IndexOf(';', StringComparison.Ordinal)];

    /// <summary>A request carrying the session's cookie, and its CSRF header on a change.</summary>
    public static HttpRequestMessage Request(HttpMethod method, string path, TestSession? session, object? json = null, bool csrf = true)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null)
        {
            request.Content = JsonContent.Create(json);
        }

        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{CookieName}={session.Cookie}");
            if (csrf && method != HttpMethod.Get)
            {
                request.Headers.Add(CsrfHeader, session.Csrf);
            }
        }

        return request;
    }

    /// <summary>Reads a JSON body after checking the status.</summary>
    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.True(status == response.StatusCode, $"Expected {(int)status}, got {(int)response.StatusCode}: {text}");
        using var json = JsonDocument.Parse(text);
        return json.RootElement.Clone();
    }

    /// <summary>Relays the outbox, runs the Projects setup consumer, then the due jobs: the organization exists after.</summary>
    public static async Task RunSetupPipelineAsync(this OrvanoAppFactory factory, CancellationToken cancellationToken)
    {
        await factory.Relay().RelayOnceAsync(cancellationToken);
        await factory.Consumers().RunConsumerOnceAsync("projects_setup", cancellationToken);
        await factory.Jobs().RunJobsOnceAsync(cancellationToken);
    }

    /// <summary>Runs an <c>account</c> host command against the database, with <paramref name="stdin"/> as its redirected input.</summary>
    public static async Task<(int Code, string Output, string Error)> RunAccountCommandAsync(string owner, string[] args, string? stdin)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:orvano"] = owner }).Build();
        using var console = new FakeConsole(stdin);
        var code = await AccountCommands.RunAsync(args, configuration, console, TestContext.Current.CancellationToken);
        return (code, console.Out.ToString()!, console.Error.ToString()!);
    }

    private sealed class FakeConsole(string? stdin) : ICommandConsole, IDisposable
    {
        private readonly StringReader _in = new(stdin ?? "");

        public bool IsInputRedirected => true;

        public TextWriter Out { get; } = new StringWriter();

        public TextWriter Error { get; } = new StringWriter();

        public string? ReadLine() => _in.ReadLine();

        public string ReadSecret(string prompt) => throw new InvalidOperationException("A redirected console never prompts.");

        public void Dispose()
        {
            _in.Dispose();
            Out.Dispose();
            Error.Dispose();
        }
    }
}
