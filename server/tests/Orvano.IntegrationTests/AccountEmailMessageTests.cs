using System.Net;
using System.Text.Json;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The instance's account emails: the list, who may read it, and the trim (spec 0024, AC-8, AC-9).</summary>
public sealed class AccountEmailMessageTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Adds an account email row as the owner.</summary>
    private static async Task<string> AddRowAsync(string owner, string kind, string status, DateTimeOffset createdAt, string to = "grace@orvano.example.com", string? error = null)
    {
        var id = EmailId.New();
        await ExecuteAsync(owner, """
            INSERT INTO email.account_messages (id, kind, to_address, account_id, invitation_id, status, attempts, error, created_at, updated_at, sent_at)
            VALUES ($1, $2, $3, CASE WHEN $2 = 'password_reset' THEN gen_random_uuid() END, CASE WHEN $2 = 'invitation' THEN gen_random_uuid() END,
                    $4, 1, $5, $6, $6, CASE WHEN $4 = 'sent' THEN $6 END)
            """, Cancel, id.Value, kind, to, status, (object?)error ?? DBNull.Value, createdAt);
        return id.ToString();
    }

    private static async Task<JsonElement> ListAsync(HttpClient client, TestSession admin, string query = "") =>
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/email/account_messages{query}", admin), Cancel), HttpStatusCode.OK, Cancel);

    private static List<string> Ids(JsonElement page) =>
        [.. page.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetString()!)];

    [Fact]
    public async Task The_list_is_newest_first_pages_by_cursor_and_filters_by_status_and_kind()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(await AddRowAsync(owner, i % 2 == 0 ? "invitation" : "password_reset", i == 3 ? "failed" : "sent", start.AddMinutes(i),
                error: i == 3 ? "550 5.1.1 No such user" : null));
        }

        // Two rows at the same time are ordered by ID.
        ids.Add(await AddRowAsync(owner, "invitation", "queued", start.AddMinutes(4)));
        var expected = ids.Take(4).Concat(ids.Skip(4).OrderBy(i => EmailId.Parse(i, null).Value)).Reverse().ToList();

        var first = await ListAsync(client, admin, "?limit=4");
        var seen = Ids(first);
        var cursor = first.GetProperty("next_cursor").GetString()!;
        var second = await ListAsync(client, admin, $"?limit=4&cursor={Uri.EscapeDataString(cursor)}");
        seen.AddRange(Ids(second));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next_cursor").ValueKind);
        Assert.Equal(expected, seen);

        var row = Assert.Single((await ListAsync(client, admin, "?status=failed")).GetProperty("data").EnumerateArray());
        Assert.Equal(ids[3], row.GetProperty("id").GetString());
        Assert.Equal("password_reset", row.GetProperty("kind").GetString());
        Assert.Equal("550 5.1.1 No such user", row.GetProperty("error").GetString());
        Assert.Equal("grace@orvano.example.com", row.GetProperty("to").GetString());
        Assert.StartsWith("acc_", row.GetProperty("account_id").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("invitation_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("sent_at").ValueKind);
        Assert.Equal(4, (await ListAsync(client, admin, "?kind=invitation")).GetProperty("data").GetArrayLength());
        Assert.Single((await ListAsync(client, admin, "?kind=password_reset&status=sent")).GetProperty("data").EnumerateArray());

        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/account_messages?status=bounced", admin), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/account_messages?kind=welcome", admin), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Theory]
    [InlineData("developer")]
    [InlineData("viewer")]
    public async Task Only_admins_read_the_list(string role)
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (_, member) = await host.JoinAsync(admin, role, Cancel);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel);

        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/account_messages", member), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/email/account_messages", secret), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/account_messages", null), Cancel), HttpStatusCode.Unauthorized, "auth.required");
    }

    [Fact]
    public async Task The_trim_keeps_account_emails_at_least_31_days_and_writes_no_event()
    {
        var (host, owner, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        var now = DateTimeOffset.UtcNow;

        // The default retention is 30 days, below the 31 day floor, so a 30.5 day old row stays.
        await AddRowAsync(owner, "invitation", "sent", now.AddDays(-32));
        await AddRowAsync(owner, "password_reset", "failed", now.AddDays(-40), error: "boom");
        var kept = await AddRowAsync(owner, "invitation", "sent", now.AddDays(-30.5));
        var fresh = await AddRowAsync(owner, "password_reset", "queued", now.AddMinutes(-1));
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        var audits = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel);

        await host.EnqueueJobAsync(EmailJobs.TrimMessages, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(
            new[] { kept, fresh }.Order(StringComparer.Ordinal),
            (await ColumnAsync(owner, "SELECT core.typeid('eml', id) FROM email.account_messages", Cancel)).Order(StringComparer.Ordinal));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.Equal(audits, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel));
    }
}
