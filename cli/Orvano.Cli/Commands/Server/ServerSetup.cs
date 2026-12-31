using System.Net;
using System.Net.Http.Headers;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// The first run through orvano's own address on the Docker network (spec 0089, AC-12, AC-13): readiness, the claim
/// with its session cookie kept by hand, the admin's membership, SMTP and its test, and the sign out. It sends
/// <c>Host: localhost</c> and, on a change, <c>Origin: http://localhost</c>, so <c>HttpsGuard</c> and
/// <c>AuthorizeStage</c> accept plain HTTP that never leaves this machine. It saves no CLI login.
/// </summary>
internal sealed class ServerSetup(CliContext context, string address, Redactor redactor)
{
    public const string SessionCookie = "__Host-orvano_session";
    public const string LocalHost = "localhost";
    public const string LocalOrigin = "http://localhost";
    public const int MaxPasswordTries = 3;

    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan MemberTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SmtpTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);

    private string? _cookie;

    private CliHost Host => context.Host;

    public string Url { get; } = $"http://{(address.Contains(':', StringComparison.Ordinal) ? $"[{address}]" : address)}:8080";

    private ApiClient Client() => new(Host, Url, null, Host.DirectHandler);

    /// <summary>Whether <c>/readyz</c> answered 200 within <see cref="ReadyTimeout"/>.</summary>
    public async Task<bool> WaitReadyAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient(Host.DirectHandler ?? Host.Handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var deadline = Host.Time.GetUtcNow() + ReadyTimeout;
        while (true)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{Url}/readyz");
                request.Headers.Host = LocalHost;
                request.Headers.TryAddWithoutValidation("User-Agent", Host.UserAgent);
                using var answer = await http.SendAsync(request, attempt.Token).ConfigureAwait(false);
                if (answer.StatusCode == HttpStatusCode.OK)
                {
                    return true;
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
                return false;
            }

            await Host.Delay(Poll, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> IsClaimedAsync(CancellationToken cancellationToken)
    {
        using var api = Client();
        var status = await api.GetAsync("/v1/setup", ServerJsonContext.Default.ServerSetupStatus, cancellationToken, Call(withCsrf: null)).ConfigureAwait(false);
        return status.Claimed;
    }

    /// <summary>
    /// Claims the instance (AC-12). A password the server refuses is asked again while <paramref name="answers"/> can,
    /// up to three tries; otherwise the server's refusal stops the run (exit 6). Answers false when another run claimed
    /// it first.
    /// </summary>
    public async Task<bool> ClaimAsync(string setupToken, ServerAdmin admin, ServerAnswers answers, CancellationToken cancellationToken)
    {
        using var api = Client();
        for (var tries = 1; ; tries++)
        {
            try
            {
                await api.PostAsync("/v1/setup/claim", new ServerClaimRequest(setupToken, admin.Email, admin.Name, admin.Password, admin.Organization),
                    ServerJsonContext.Default.ServerClaimRequest, ServerJsonContext.Default.ServerSessionBody,
                    Call(withCsrf: null) with { OnHeaders = TakeCookie, Retry = false }, cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (CliException e) when (e.Code == "setup.already_claimed")
            {
                return false;
            }
            catch (CliException e) when (e.Code == "request.validation_failed" && e.Errors.Count > 0 && e.Errors.All(field => field.Field == "password")
                && answers.CanAskPasswordAgain && tries < MaxPasswordTries)
            {
                admin = admin with { Password = answers.AskPasswordAgain(e.Errors[0].Detail) };
            }
        }

        if (_cookie is null)
        {
            throw CliErrors.Unexpected($"The claim answered no {SessionCookie} cookie.");
        }

        redactor.Add(_cookie);
        return true;
    }

    /// <summary>The CSRF token of the claim's session, once the organization made for the claim lists the admin.</summary>
    public async Task<string> WaitForAdminAsync(string dir, CancellationToken cancellationToken)
    {
        using var api = Client();
        var deadline = Host.Time.GetUtcNow() + MemberTimeout;
        while (true)
        {
            var session = await api.GetAsync("/v1/account/session", ServerJsonContext.Default.ServerSessionBody, cancellationToken, Call(withCsrf: null)).ConfigureAwait(false);
            if (session is { Access: "member", Role: "admin", CsrfToken: { } csrf })
            {
                redactor.Add(csrf);
                return csrf;
            }

            if (Host.Time.GetUtcNow() >= deadline)
            {
                throw CliErrors.ServerStartFailed($"The admin did not become a member of the organization within {MemberTimeout.TotalSeconds:0} seconds.", dir);
            }

            await Host.Delay(Poll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Saves SMTP and sends the test email to the admin (AC-13). Neither failure stops the run: the answer is
    /// <c>saved</c>, <c>test_failed</c> or <c>failed</c>, with its warning added to <paramref name="warnings"/>.
    /// </summary>
    public async Task<string> SmtpAsync(ServerSmtp smtp, string adminEmail, string csrf, string settingsPage, List<string> warnings, CancellationToken cancellationToken)
    {
        using var api = Client();
        try
        {
            await api.CallAsync(HttpMethod.Patch, "/v1/email/smtp",
                new ServerSmtpRequest(smtp.Host, smtp.Port, smtp.Security, smtp.Username, smtp.Password, smtp.FromAddress, smtp.FromName),
                ServerJsonContext.Default.ServerSmtpRequest, ServerJsonContext.Default.JsonElement,
                Call(csrf) with { Timeout = SmtpTimeout, Retry = false }, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e)
        {
            warnings.Add($"SMTP was not saved: {Reason(e)}. Your instance is claimed: sign in at {settingsPage} and set SMTP on the Instance settings page.");
            return "failed";
        }

        try
        {
            await api.PostAsync("/v1/email/smtp/test", new ServerTestEmailRequest(adminEmail), ServerJsonContext.Default.ServerTestEmailRequest,
                ServerJsonContext.Default.JsonElement, Call(csrf) with { Timeout = TestTimeout, Retry = false }, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e)
        {
            warnings.Add($"The test email did not go out: {Reason(e)}. The SMTP settings are saved; fix them on the Instance settings page at {settingsPage}.");
            return "test_failed";
        }

        return "saved";
    }

    /// <summary>Ends the claim's session; a failure is a warning, since it ends on its own.</summary>
    public async Task SignOutAsync(string csrf, List<string> warnings, CancellationToken cancellationToken)
    {
        using var api = Client();
        try
        {
            await api.DeleteAsync("/v1/account/session", Call(csrf), cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e)
        {
            warnings.Add($"The session the setup used could not be signed out ({e.Code}); it ends on its own.");
        }

        _cookie = null;
    }

    private string Reason(CliException e) =>
        redactor.Clean(e.Errors.Count > 0 ? string.Join("; ", e.Errors.Select(field => $"{field.Field}: {field.Detail}")) : e.Detail).TrimEnd('.');

    // A console call: no token, the session cookie sent by hand (.NET's jar would not send a Secure cookie over http),
    // Host: localhost, its own Origin, and the CSRF header on a change.
    private CallOptions Call(string? withCsrf)
    {
        var headers = new List<KeyValuePair<string, string>> { new("Host", LocalHost), new("Origin", LocalOrigin) };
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
}

/// <summary>The HTTPS check of spec 0089, AC-14, and the DNS lookup of AC-8, for the domain and the console's own (spec 0105).</summary>
internal static class ServerHttps
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);

    /// <summary><c>ok</c> once Caddy on this machine serves a valid certificate for the domain; <c>pending</c> after 90 seconds.</summary>
    public static async Task<string> CheckAsync(CliHost host, string domain, CancellationToken cancellationToken)
    {
        if (IsLocal(domain))
        {
            return "local";
        }

        var deadline = host.Time.GetUtcNow() + Timeout;
        while (true)
        {
            if (await host.CheckTls(new IPEndPoint(IPAddress.Loopback, 443), domain, cancellationToken).ConfigureAwait(false) is null)
            {
                return "ok";
            }

            if (host.Time.GetUtcNow() >= deadline)
            {
                return "pending";
            }

            await host.Delay(Poll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A name Caddy signs a local certificate for: <c>localhost</c> or a name under it.</summary>
    private static bool IsLocal(string domain) => domain == ServerSetup.LocalHost || domain.EndsWith("." + ServerSetup.LocalHost, StringComparison.Ordinal);

    /// <summary>The checks of both names as one word (spec 0105): <c>pending</c> while either is, else <c>ok</c>, else <c>local</c>.</summary>
    public static string Both(string domain, string? console) =>
        domain == "pending" || console == "pending" ? "pending" : domain == "ok" || console == "ok" ? "ok" : domain;

    /// <summary>The domain's A and AAAA records, printed for a check by eye, or a warning when it has none.</summary>
    public static async Task ShowDnsAsync(CliContext context, string domain, List<string> warnings, CancellationToken cancellationToken)
    {
        if (IsLocal(domain))
        {
            return;
        }

        var addresses = await context.Host.ResolveHost(domain, cancellationToken).ConfigureAwait(false);
        if (addresses.Count == 0)
        {
            warnings.Add($"{domain} has no A or AAAA record yet. Point it at this server; Caddy gets its certificate once it does.");
            return;
        }

        context.Output.Notice($"{domain} points at {string.Join(", ", addresses.Select(a => a.ToString()).Distinct(StringComparer.Ordinal))}: check they point at this server.");
    }
}
