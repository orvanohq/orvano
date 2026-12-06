using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The project's email records: the list, the wall, the trim and the project cleanup (spec 0017, AC-15, AC-16).</summary>
public sealed class EmailMessageTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Adds an email row as the owner, which the wall does not bind.</summary>
    private static async Task<string> AddRowAsync(string owner, string project, string kind, string status, DateTimeOffset createdAt, string to = "ada@users.example.com", string? error = null)
    {
        var id = EmailId.New();
        await ExecuteAsync(owner, """
            INSERT INTO email.messages (id, project_id, kind, to_address, status, attempts, error, created_at, updated_at, sent_at)
            VALUES ($1, $2, $3, $4, $5, 1, $6, $7, $7, CASE WHEN $5 = 'sent' THEN $7 END)
            """, Cancel, id.Value, ProjectId.Parse(project, null).Value, kind, to, status, (object?)error ?? DBNull.Value, createdAt);
        return id.ToString();
    }

    [Fact]
    public async Task The_list_is_newest_first_pages_by_cursor_and_filters_by_status_and_kind()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(await AddRowAsync(owner, project, i % 2 == 0 ? "magic_link" : "passcode", i == 3 ? "failed" : "sent", start.AddMinutes(i),
                error: i == 3 ? "550 5.1.1 No such user" : null));
        }

        // Two rows at the same time are ordered by ID.
        ids.Add(await AddRowAsync(owner, project, "verification", "queued", start.AddMinutes(4)));
        var expected = ids.Take(4).Concat(ids.Skip(4).OrderBy(i => EmailId.Parse(i, null).Value)).Reverse().ToList();

        var first = await client.ListEmailsAsync(admin, project, Cancel, "?limit=4");
        var seen = first.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetString()!).ToList();
        var cursor = first.GetProperty("next_cursor").GetString()!;
        var second = await client.ListEmailsAsync(admin, project, Cancel, $"?limit=4&cursor={Uri.EscapeDataString(cursor)}");
        seen.AddRange(second.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetString()!));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next_cursor").ValueKind);
        Assert.Equal(expected, seen);

        var failed = (await client.ListEmailsAsync(admin, project, Cancel, "?status=failed")).GetProperty("data").EnumerateArray().ToList();
        var row = Assert.Single(failed);
        Assert.Equal(ids[3], row.GetProperty("id").GetString());
        Assert.Equal("550 5.1.1 No such user", row.GetProperty("error").GetString());
        Assert.Equal("passcode", row.GetProperty("kind").GetString());
        Assert.Equal("ada@users.example.com", row.GetProperty("to").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("user_id").ValueKind);
        Assert.Equal(3, (await client.ListEmailsAsync(admin, project, Cancel, "?kind=magic_link")).GetProperty("data").GetArrayLength());
        Assert.Single((await client.ListEmailsAsync(admin, project, Cancel, "?kind=passcode&status=sent")).GetProperty("data").EnumerateArray());

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/messages?status=bounced", admin, project), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/messages?kind=welcome", admin, project), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/messages", admin, null), Cancel), HttpStatusCode.BadRequest, "project.required");
    }

    [Fact]
    public async Task Another_projects_rows_are_invisible_to_the_api_and_behind_the_wall()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var a = await client.CreateProjectIdAsync(admin, "A", Cancel);
        var b = await client.CreateProjectIdAsync(admin, "B", Cancel);
        var mine = await AddRowAsync(owner, a, "magic_link", "sent", DateTimeOffset.UtcNow);
        await AddRowAsync(owner, b, "magic_link", "sent", DateTimeOffset.UtcNow);
        await AddRowAsync(owner, b, "passcode", "failed", DateTimeOffset.UtcNow);

        var list = (await client.ListEmailsAsync(admin, a, Cancel)).GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(mine, Assert.Single(list).GetProperty("id").GetString());

        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await using (var set = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction))
        {
            set.Parameters.AddWithValue(ProjectId.Parse(a, null).Value.ToString());
            await set.ExecuteNonQueryAsync(Cancel);
        }

        await using var count = new NpgsqlCommand("SELECT count(*) FROM email.messages", connection, transaction);
        Assert.Equal(1L, await count.ExecuteScalarAsync(Cancel));
        await transaction.RollbackAsync(Cancel);
    }

    [Fact]
    public async Task The_trim_removes_rows_past_the_retention_in_every_project_and_writes_no_event()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var a = await client.CreateProjectIdAsync(admin, "A", Cancel);
        var b = await client.CreateProjectIdAsync(admin, "B", Cancel);
        var now = DateTimeOffset.UtcNow;
        await AddRowAsync(owner, a, "magic_link", "sent", now.AddDays(-31));
        var keptA = await AddRowAsync(owner, a, "magic_link", "sent", now.AddDays(-29));
        await AddRowAsync(owner, b, "passcode", "failed", now.AddDays(-40));
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        await host.EnqueueJobAsync(EmailJobs.TrimMessages, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal([keptA], await ColumnAsync(owner, "SELECT core.typeid('eml', id) FROM email.messages", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        await host.Scheduler().SyncCodeSchedulesAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name = 'email.messages.trim' AND cron = '50 3 * * *'", Cancel));
    }

    [Fact]
    public async Task Deleting_a_project_removes_its_templates_and_email_rows_and_keeps_the_others()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("email_projects", Cancel);
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        var kept = await client.CreateProjectIdAsync(admin, "Kept", Cancel);
        foreach (var project in new[] { gone, kept })
        {
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/email/auth_templates/passcode", admin, project, new { subject = "Code {{code}}" }), Cancel), HttpStatusCode.OK, Cancel);
            await AddRowAsync(owner, project, "passcode", "sent", DateTimeOffset.UtcNow);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("email_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        foreach (var table in new[] { "email.auth_templates", "email.messages" })
        {
            Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} WHERE core.typeid('prj', project_id) = $1", Cancel, gone));
            Assert.Equal(1L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} WHERE core.typeid('prj', project_id) = $1", Cancel, kept));
        }
    }
}
