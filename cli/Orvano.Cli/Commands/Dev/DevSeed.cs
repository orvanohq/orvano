using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Dev;

/// <summary>
/// The seed of a local stack through its public API (spec 0059, AC-5 to AC-7): claim, CLI login, SMTP and project.
/// Each step is recorded in <c>state.json</c> (or <c>credentials.json</c>) as it finishes and skipped once done, so an
/// interrupted run carries on. It talks only to <c>http://localhost:&lt;port&gt;</c>, never to <c>ORVANO_URL</c>.
/// </summary>
internal sealed class DevSeed(CliContext context, DevStack stack, DevState state, string url)
{
    public const string SessionCookie = "__Host-orvano_session";
    public const string AdminName = "Local admin";
    public const string OrganizationName = "Local dev";

    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan MemberTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ExchangeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);

    private CliHost Host => context.Host;

    /// <summary>The console session the claim or a password sign in answered; signed out after the CLI login.</summary>
    private string? _cookie;

    public async Task RunAsync(string setupToken, CancellationToken cancellationToken)
    {
        await WaitReadyAsync(cancellationToken).ConfigureAwait(false);
        using var anonymous = new ApiClient(Host, url, null);
        if (!state.Claimed)
        {
            await ClaimAsync(anonymous, setupToken, cancellationToken).ConfigureAwait(false);
        }

        var token = await EnsureLoginAsync(anonymous, cancellationToken).ConfigureAwait(false);
        using var api = new ApiClient(Host, url, token);
        if (!state.SmtpSaved)
        {
            await api.CallAsync(HttpMethod.Patch, "/v1/email/smtp",
                new DevSmtpRequest("mailpit", 1025, "none", "no-reply@orvano.localhost", "Orvano local"), DevJsonContext.Default.DevSmtpRequest,
                DevJsonContext.Default.JsonElement, new CallOptions(), cancellationToken).ConfigureAwait(false);
            state.SmtpSaved = true;
            stack.WriteState(state);
        }
    }

    /// <summary>Creates the project, or takes the one with exactly that name when it exists (AC-7).</summary>
    public async Task<DevProject> EnsureProjectAsync(string name, CancellationToken cancellationToken)
    {
        if (state.Project is { } done)
        {
            return done;
        }

        var token = context.Config.Load().Instances[url].Token;
        using var api = new ApiClient(Host, url, token);
        ProjectBody project;
        try
        {
            project = await api.PostAsync("/v1/projects", new DevCreateProjectRequest(name), DevJsonContext.Default.DevCreateProjectRequest,
                CliJsonContext.Default.ProjectBody, new CallOptions(), cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e) when (e.Code == "project.name_taken")
        {
            var found = CliContext.FindByName(await CliContext.ListProjectsAsync(api, cancellationToken).ConfigureAwait(false), name);
            project = new ProjectBody(found.Id, found.Name ?? name);
        }

        state.Project = new DevProject(project.Id, project.Name);
        stack.WriteState(state);
        return state.Project;
    }

    // ---- Ready (AC-5): GET /readyz through Caddy answers 200 ----------------------------------------------------

    private async Task WaitReadyAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient(Host.Handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var deadline = Host.Time.GetUtcNow() + ReadyTimeout;
        while (true)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{url}/readyz");
                request.Headers.TryAddWithoutValidation("User-Agent", Host.UserAgent);
                using var answer = await http.SendAsync(request, attempt.Token).ConfigureAwait(false);
                if (answer.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            if (Host.Time.GetUtcNow() >= deadline)
            {
                throw CliErrors.DevStartFailed($"Orvano did not become ready at {url}/readyz within {ReadyTimeout.TotalSeconds:0} seconds.", stack.Name);
            }

            await Host.Delay(Poll, cancellationToken).ConfigureAwait(false);
        }
    }

    // ---- Claim (AC-5) -------------------------------------------------------------------------------------------

    private async Task ClaimAsync(ApiClient anonymous, string setupToken, CancellationToken cancellationToken)
    {
        try
        {
            await anonymous.PostAsync("/v1/setup/claim",
                new DevClaimRequest(setupToken, state.Admin.Email, AdminName, state.Admin.Password, OrganizationName), DevJsonContext.Default.DevClaimRequest,
                DevJsonContext.Default.DevSessionBody, CookieCall(withCsrf: null) with { OnHeaders = TakeCookie }, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e) when (e.Code == "setup.already_claimed")
        {
            // An earlier run claimed but stopped before recording it: the stored admin signs in, or the state is lost.
            await PasswordSignInAsync(anonymous, lost: true, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e) when (e.Code == "setup.token_invalid")
        {
            throw CliErrors.DevStateLost(stack.Name);
        }

        if (_cookie is null)
        {
            throw CliErrors.Unexpected($"The claim at {url} answered no {SessionCookie} cookie.");
        }

        state.Claimed = true;
        stack.WriteState(state);
    }

    // ---- CLI login (AC-6) ---------------------------------------------------------------------------------------

    /// <summary>The saved CLI login for the local URL, made or replaced when missing or refused.</summary>
    private async Task<string> EnsureLoginAsync(ApiClient anonymous, CancellationToken cancellationToken)
    {
        if (_cookie is null && context.Config.Load().Instances.TryGetValue(url, out var saved) && InstanceUrl.IsCliToken(saved.Token))
        {
            using var api = new ApiClient(Host, url, saved.Token);
            try
            {
                await api.GetAsync("/v1/account/session", DevJsonContext.Default.DevSessionBody, cancellationToken).ConfigureAwait(false);
                return saved.Token;
            }
            catch (CliException e) when (e.Status == 401)
            {
                // A stale token (ended, or made for an older stack on this port): sign in again below.
            }
        }

        if (_cookie is null)
        {
            await PasswordSignInAsync(anonymous, lost: false, cancellationToken).ConfigureAwait(false);
        }

        var session = await WaitForAdminAsync(anonymous, cancellationToken).ConfigureAwait(false);
        var csrf = session.CsrfToken ?? throw CliErrors.Unexpected($"The console session at {url} answered no csrf_token.");
        var start = await anonymous.PostAsync("/v1/account/cli_logins", new CliLoginStartRequest(ClientName(Host.MachineName)),
            CliJsonContext.Default.CliLoginStartRequest, CliJsonContext.Default.CliLoginStart,
            new CallOptions { Idempotent = false, Authenticated = false }, cancellationToken).ConfigureAwait(false);
        await anonymous.CallAsync<object, JsonElement>(HttpMethod.Post, $"/v1/account/cli_logins/{Uri.EscapeDataString(start.UserCode)}/approve", null, null,
            DevJsonContext.Default.JsonElement, CookieCall(csrf) with { Idempotent = false }, cancellationToken).ConfigureAwait(false);
        var exchanged = await ExchangeAsync(anonymous, start.DeviceCode, cancellationToken).ConfigureAwait(false);
        var token = exchanged.Token ?? throw CliErrors.Unexpected("The approved sign in answered no token.");

        var file = context.Config.Load();
        file.Instances[url] = new StoredCredential(token, exchanged.Session.Id, exchanged.Account.Email, exchanged.Session.ExpiresAt, Host.Time.GetUtcNow());
        file.DefaultUrl ??= url;
        context.Config.Save(file);

        try
        {
            await anonymous.DeleteAsync("/v1/account/session", CookieCall(csrf) with { Idempotent = false }, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e)
        {
            context.Output.Notice($"Warning: the console session the CLI used could not be signed out ({e.Code}); it ends on its own.");
        }

        _cookie = null;
        return token;
    }

    private async Task<CliLoginToken> ExchangeAsync(ApiClient anonymous, string deviceCode, CancellationToken cancellationToken)
    {
        var deadline = Host.Time.GetUtcNow() + ExchangeTimeout;
        while (true)
        {
            try
            {
                return await anonymous.PostAsync("/v1/account/cli_logins/exchange", new CliLoginExchangeRequest(deviceCode),
                    CliJsonContext.Default.CliLoginExchangeRequest, CliJsonContext.Default.CliLoginToken,
                    new CallOptions { Idempotent = false, Retry = false, Authenticated = false }, cancellationToken).ConfigureAwait(false);
            }
            catch (CliException e) when (e.Code == "auth.cli_login_pending" && Host.Time.GetUtcNow() < deadline)
            {
                await Host.Delay(Poll, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The session, once the organization made for the claim lists the admin (AC-5).</summary>
    private async Task<DevSessionBody> WaitForAdminAsync(ApiClient anonymous, CancellationToken cancellationToken)
    {
        var deadline = Host.Time.GetUtcNow() + MemberTimeout;
        while (true)
        {
            var session = await anonymous.GetAsync("/v1/account/session", DevJsonContext.Default.DevSessionBody, cancellationToken, CookieCall(withCsrf: null))
                .ConfigureAwait(false);
            if (session is { Access: "member", Role: "admin" })
            {
                return session;
            }

            if (Host.Time.GetUtcNow() >= deadline)
            {
                throw CliErrors.DevStartFailed($"The local admin did not become a member of its organization within {MemberTimeout.TotalSeconds:0} seconds.", stack.Name);
            }

            await Host.Delay(Poll, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PasswordSignInAsync(ApiClient anonymous, bool lost, CancellationToken cancellationToken)
    {
        try
        {
            await anonymous.PostAsync("/v1/account/sessions", new DevSignInRequest(state.Admin.Email, state.Admin.Password), DevJsonContext.Default.DevSignInRequest,
                DevJsonContext.Default.DevSessionBody, CookieCall(withCsrf: null) with { OnHeaders = TakeCookie }, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e) when (e.Code is "auth.invalid_credentials" or "auth.sign_in_throttled" || e.Status == 401)
        {
            throw lost ? CliErrors.DevStateLost(stack.Name) : CliErrors.DevLoginFailed(url, stack.Name);
        }

        if (_cookie is null)
        {
            throw CliErrors.Unexpected($"The sign in at {url} answered no {SessionCookie} cookie.");
        }
    }

    // A console call: no token, the session cookie sent by hand (no cookie jar: .NET would not send a Secure cookie
    // over http), the local Origin, and the CSRF header on a change.
    private CallOptions CookieCall(string? withCsrf)
    {
        var headers = new List<KeyValuePair<string, string>> { new("Origin", url) };
        if (_cookie is not null)
        {
            headers.Add(new("Cookie", $"{SessionCookie}={_cookie}"));
        }

        if (withCsrf is not null)
        {
            headers.Add(new("Orvano-Csrf", withCsrf));
        }

        return new CallOptions { Authenticated = false, Idempotent = false, Headers = headers };
    }

    private void TakeCookie(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Set-Cookie", out var cookies))
        {
            return;
        }

        foreach (var cookie in cookies)
        {
            if (cookie.StartsWith($"{SessionCookie}=", StringComparison.Ordinal))
            {
                var value = cookie[(SessionCookie.Length + 1)..];
                var end = value.IndexOf(';', StringComparison.Ordinal);
                _cookie = end < 0 ? value : value[..end];
            }
        }
    }

    /// <summary><c>orvano dev on &lt;host&gt;</c>, control characters removed and cut to 100 characters (AC-6).</summary>
    public static string ClientName(string machine)
    {
        var name = new string($"orvano dev on {machine}".Where(c => !char.IsControl(c)).ToArray()).Trim();
        return name.Length > 100 ? name[..100] : name;
    }
}
