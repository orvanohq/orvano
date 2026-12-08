using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// No user management change leaks an email or a password (spec 0027, AC-20): with <c>Debug</c> logs, across label,
/// email, verified and password edits from a key and the console, a block and its refused sign in, a turned off method,
/// closed sign ups and a delete, no log line, problem body or audit row holds an email or a password, and no event holds
/// a password. <c>orvano.auth.user_changes</c> counts by <c>change</c> and <c>orvano.auth.sign_in_refusals</c> by
/// <c>reason</c>.
/// </summary>
public sealed class UserManagementLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string NewPassword = "copper meadow lantern 73";
    private static readonly string[] ProLabel = ["pro"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-20
    [Fact]
    public async Task User_changes_and_refusals_leave_no_email_or_password_in_logs_problems_or_audit_rows_and_count_by_tag()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name is "orvano.auth.user_changes" or "orvano.auth.sign_in_refusals")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.LinkProjectAsync(admin, null, Cancel);
        var email = NewEmail();
        var moved = NewEmail();
        var refused = NewEmail();
        var user = UserOf(await client.SignUpAsync(project, email, Cancel)).UserId;
        var path = $"/v1/auth/users/{user}";

        var problems = new StringBuilder();
        async Task<HttpStatusCode> SendAsync(HttpRequestMessage request)
        {
            using var response = await client.SendAsync(request, Cancel);
            if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
            {
                problems.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
            }

            return response.StatusCode;
        }

        HttpRequestMessage SignIn(string address, string password) =>
            Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = address, password });

        // Edits from a key and from the console, a refused one among them.
        Assert.Equal(HttpStatusCode.OK, await SendAsync(WithKey(HttpMethod.Patch, $"/v1/users/{user}", key, project, new { labels = ProLabel, email_verified = true })));
        Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(InProject(HttpMethod.Patch, path, admin, project, new { email = "not an email", password = "tiny7x" })));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(InProject(HttpMethod.Patch, path, admin, project, new { email = moved })));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(WithKey(HttpMethod.Patch, $"/v1/users/{user}", key, project, new { password = NewPassword })));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(InProject(HttpMethod.Get, $"/v1/auth/users?search={Uri.EscapeDataString(moved)}&label=pro&blocked=false", admin, project)));

        // A block and the refused sign in, then unblock.
        Assert.Equal(HttpStatusCode.OK, await SendAsync(InProject(HttpMethod.Patch, path, admin, project, new { blocked = true })));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(SignIn(moved, UserPassword)));
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(SignIn(moved, NewPassword)));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(WithKey(HttpMethod.Patch, $"/v1/users/{user}", key, project, new { blocked = false })));

        // A turned off method, then closed sign ups.
        Assert.Equal(HttpStatusCode.OK, await SendAsync(InProject(HttpMethod.Patch, "/v1/auth/sign_in_methods", admin, project, new { password = false })));
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(SignIn(moved, NewPassword)));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(InProject(HttpMethod.Patch, "/v1/auth/sign_in_methods", admin, project, new { password = true, sign_up = false })));
        Assert.Equal(HttpStatusCode.Forbidden,
            await SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = refused, password = NewPassword })));

        // The sessions, then the delete.
        Assert.Equal(HttpStatusCode.Created, await SendAsync(SignIn(moved, NewPassword)));
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(InProject(HttpMethod.Delete, $"{path}/sessions", admin, project)));
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{user}", key, project)));

        var audit = string.Join('\n', await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events", Cancel));
        var events = string.Join('\n', await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events", Cancel));
        var texts = new Dictionary<string, string> { ["logs"] = host.Logs.AllText, ["problem bodies"] = problems.ToString(), ["audit rows"] = audit };
        foreach (var (where, text) in texts)
        {
            foreach (var address in new[] { email, moved, refused })
            {
                Assert.False(text.Contains(address, StringComparison.OrdinalIgnoreCase), $"The {where} hold an email.");
            }
        }

        foreach (var (where, text) in texts.Append(new("events", events)))
        {
            foreach (var password in new[] { UserPassword, NewPassword, "tiny7x" })
            {
                Assert.False(text.Contains(password, StringComparison.Ordinal), $"The {where} hold a password.");
            }
        }

        // A listener hears every host in the process: each series was measured at least once.
        Assert.Contains("orvano.auth.user_changes change=blocked", measured);
        Assert.Contains("orvano.auth.user_changes change=unblocked", measured);
        Assert.Contains("orvano.auth.user_changes change=sessions_ended", measured);
        Assert.Contains("orvano.auth.user_changes change=deleted", measured);
        Assert.Contains("orvano.auth.sign_in_refusals reason=user_blocked", measured);
        Assert.Contains("orvano.auth.sign_in_refusals reason=method_disabled", measured);
        Assert.Contains("orvano.auth.sign_in_refusals reason=sign_up_disabled", measured);
    }
}
