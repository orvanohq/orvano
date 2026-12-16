using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.FileColumnTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0051, the Beta isolation suite: a row link never reaches a file its reader may not read (AC-5 to AC-8, AC-11, AC-19).</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class FileColumnIsolationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A table any caller reads, with a file column on each bucket.</summary>
    private static object[] Gallery() =>
    [
        CreateTable("gallery"),
        FileColumn("gallery", "photo", "private"),
        FileColumn("gallery", "cover", "public"),
        SetRules("gallery", read: ["any"], create: ["any"], update: ["owner"], delete: ["owner"]),
    ];

    [Fact]
    public async Task Guests_and_agents_without_admin_follow_the_buckets_rules()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        await client.MigrateAsync(admin, project, Gallery());
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var photo = await client.UploadIdAsync(a.AccessToken, project, "private");
        var cover = await client.UploadIdAsync(a.AccessToken, project, "public");
        await client.InsertAsync(a.AccessToken, project, "gallery", new { photo, cover });
        var plain = $"{OrvanoAppFactory.TestPublicUrl}/v1/storage/files/{project}/public/{cover}";

        // A guest reads the row: no link to A's private file, the plain public link.
        var guest = Assert.Single(await client.ListAsync(null, project, "gallery"));
        Assert.Equal((photo, null, null), LinkOf(guest, "photo"));
        Assert.Equal(plain, LinkOf(guest, "cover").Url);

        // An agent without admin reads as a guest; one with admin bypasses the rules.
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["database.read"]);
        var asAgent = (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/gallery", agent, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").EnumerateArray().Single();
        Assert.Equal((photo, null, null), LinkOf(asAgent, "photo"));
        var (_, adminAgent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["database.read", "admin"]);
        var asAdminAgent = (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/gallery", adminAgent, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").EnumerateArray().Single();
        Assert.NotNull(LinkOf(asAdminAgent, "photo").Url);

        // An agent without admin writes as a guest: a guest may read no private file, so it may name none.
        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["database.read", "database.write"]);
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/gallery", writer, project, new { photo }), Cancel),
            HttpStatusCode.UnprocessableEntity, "db.file_not_found");
    }

    [Fact]
    public async Task A_row_link_dies_with_its_file_and_never_crosses_projects()
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        var (other, otherKey) = await client.FileProjectAsync(admin, "Other");
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var photo = await client.UploadIdAsync(a.AccessToken, project, "private");
        var post = (await client.InsertAsync(a.AccessToken, project, "posts", new { photo })).GetProperty("id").GetString()!;
        var url = LinkOf(await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{post}", a.AccessToken, project)), "photo").Url!;

        // The row link is the link file.sign_url makes for the same expiry.
        var expires = long.Parse(new Uri(url).Query.Split('&')[0]["?expires=".Length..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(url, await client.SignUrlAsync(a.AccessToken, project, "private", photo, expires - clock.GetUtcNow().ToUnixTimeSeconds()));

        // Another project's row holding this file's UUID answers no link, even to its server key.
        await AsRoleAsync(host, other, "owner", "INSERT INTO posts (photo) VALUES ($1)", Wire.Ids.FileId.Parse(photo, null).Value);
        var planted = Assert.Single(await client.ListAsync(otherKey, other, "posts"));
        Assert.Equal((photo, null, null), LinkOf(planted, "photo"));

        // Replacing the file voids the link a row read gave; deleting it voids the next one, and the row answers no link.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(PathOf(url), Cancel)).StatusCode);
        await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, $"private/files/{photo}/content", a.AccessToken, project, content: Form(Encoding.UTF8.GetBytes("new"), "x.txt", "text/plain")), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.False((await client.GetAsync(PathOf(url), Cancel)).IsSuccessStatusCode);
        var fresh = LinkOf(await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{post}", a.AccessToken, project)), "photo").Url!;
        Assert.NotEqual(url, fresh);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Files(HttpMethod.Delete, $"private/files/{photo}", a.AccessToken, project), Cancel)).StatusCode);
        Assert.False((await client.GetAsync(PathOf(fresh), Cancel)).IsSuccessStatusCode);
        Assert.Equal((photo, null, null), LinkOf(await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{post}", a.AccessToken, project)), "photo"));
    }

    [Fact]
    public async Task A_bucket_that_lets_users_read_gives_every_user_a_link()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        await client.CreateBucketAsync(admin, project, new { name = "team", rules = new { read = L("users"), create = L("users"), update = L("owner"), delete = L("owner") } });
        await client.MigrateAsync(admin, project, FileColumn("posts", "doc", "team"));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var doc = await client.UploadIdAsync(a.AccessToken, project, "team");
        var post = (await client.InsertAsync(a.AccessToken, project, "posts", new { doc })).GetProperty("id").GetString()!;

        var url = LinkOf(await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{post}", b.AccessToken, project)), "doc").Url!;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(PathOf(url), Cancel)).StatusCode);

        // B may also write A's file into B's own post, since B may read it.
        Assert.Equal(doc, LinkOf(await client.InsertAsync(b.AccessToken, project, "posts", new { doc }), "doc").Id);
    }

    [Fact]
    public async Task A_bucket_made_again_under_the_same_name_answers_only_its_own_files()
    {
        // covers: AC-2 (a deleted bucket changes no schema document), AC-5 (no link for a file that is gone), AC-11
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var old = await client.UploadIdAsync(a.AccessToken, project, "private");
        var post = (await client.InsertAsync(a.AccessToken, project, "posts", new { photo = old })).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(InProject(HttpMethod.Delete, "/v1/storage/buckets/private", admin, project), Cancel)).StatusCode);
        Assert.Equal((old, null, null), LinkOf(await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{post}", a.AccessToken, project)), "photo"));

        // The column still names the bucket; a new bucket of that name answers for its own files only.
        await client.CreateBucketAsync(admin, project, PrivateBucket);
        var schema = await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/schema", admin, project), Cancel);
        Assert.Contains("\"bucket\":\"private\"", await schema.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal((old, null, null), LinkOf(await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{post}", a.AccessToken, project)), "photo"));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Rows(HttpMethod.Post, "posts", a.AccessToken, project, new { photo = old }), Cancel),
            (HttpStatusCode)422, "db.file_not_found");

        var fresh = await client.UploadIdAsync(a.AccessToken, project, "private");
        var link = LinkOf(await client.InsertAsync(a.AccessToken, project, "posts", new { photo = fresh }), "photo");
        Assert.Equal(fresh, link.Id);
        Assert.NotNull(link.Url);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(link.Url, Cancel)).StatusCode);
    }

    [Fact]
    public async Task Steps_expansions_and_replays_answer_links_and_events_and_filters_keep_the_id()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        await client.MigrateAsync(admin, project,
            CreateTable("comments"),
            AddColumn("comments", "post", "relation", references: "posts", onDelete: "cascade"),
            SetRules("comments", read: ["users"], create: ["users"], update: ["owner"], delete: ["owner"]));
        await host.StartRealtimeAsync();
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var photo = await client.UploadIdAsync(a.AccessToken, project, "private");

        // A filtered subscription on the fil_ ID hears the row; the event carries the ID text, not a link.
        var (socket, _) = await host.SignedInAsync(project, a.AccessToken);
        await using var _s = socket;
        await socket.SubscribeAsync("mine", "db.default.posts", new Dictionary<string, object> { ["photo"] = photo });

        // A transaction step answers the link.
        var steps = (await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/db/default/transactions", key, project, new
        {
            steps = new object[] { new { op = "create", table = "posts", data = new { photo, owner_id = a.UserId } } },
        }), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("results").EnumerateArray().Single().GetProperty("row");
        var post = steps.GetProperty("id").GetString()!;
        Assert.Equal(photo, LinkOf(steps, "photo").Id);
        Assert.NotNull(LinkOf(steps, "photo").Url);

        var payload = Assert.Single(await PayloadsAsync(owner, project, "db.row.created"));
        Assert.Equal(photo, payload.GetProperty("row").GetProperty("photo").GetString());

        await host.DeliverAsync();
        var (subscriptions, message) = await socket.ExpectEventAsync();
        Assert.Equal(["mine"], subscriptions);
        Assert.Equal(photo, message.GetProperty("data").GetProperty("row").GetProperty("photo").GetString());

        // A relation expansion answers the link for each reader.
        await client.InsertAsync(b.AccessToken, project, "comments", new { post });
        var forA = Assert.Single(await client.ListAsync(a.AccessToken, project, "comments?select=id,parent:post(photo)"));
        Assert.NotNull(LinkOf(forA.GetProperty("parent"), "photo").Url);
        var forB = Assert.Single(await client.ListAsync(b.AccessToken, project, "comments?select=id,parent:post(photo)"));
        Assert.Equal((photo, null, null), LinkOf(forB.GetProperty("parent"), "photo"));

        // An idempotent replay answers the first answer, link included.
        string? first = null;
        for (var i = 0; i < 2; i++)
        {
            var request = Rows(HttpMethod.Post, "posts", a.AccessToken, project, new { photo });
            request.Headers.Add("Idempotency-Key", "file-once");
            using var response = await client.SendAsync(request, Cancel);
            var body = await response.Content.ReadAsStringAsync(Cancel);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            first ??= body;
            Assert.Equal(first, body);
        }
    }

    [Fact]
    public async Task When_storage_cannot_answer_a_read_succeeds_with_no_links_and_the_meters_count()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name is "orvano.storage.row_links" or "orvano.storage.row_files.deleted")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var photo = await client.UploadIdAsync(a.AccessToken, project, "private");
        var cover = await client.UploadIdAsync(a.AccessToken, project, "public");
        var post = (await client.InsertAsync(a.AccessToken, project, "posts", new { photo, cover })).GetProperty("id").GetString()!;
        await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{post}", b.AccessToken, project));

        var app = host.Services.GetRequiredService<Orvano.Infrastructure.Database.DatabaseLogins>().AppUser;
        await ExecuteAsync(owner, $"REVOKE SELECT ON storage.files FROM \"{app}\"", Cancel);
        try
        {
            var row = await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{post}", a.AccessToken, project));
            Assert.Equal((photo, null, null), LinkOf(row, "photo"));
            Assert.Equal((cover, null, null), LinkOf(row, "cover"));

            // The write check fails closed, as a server fault: never a rules refusal mapped from Storage's own error.
            var refused = await client.SendAsync(Rows(HttpMethod.Post, "posts", a.AccessToken, project, new { photo }), Cancel);
            Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
            Assert.Contains("\"internal.error\"", await refused.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(owner, $"GRANT SELECT ON storage.files TO \"{app}\"", Cancel);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"posts/{post}", a.AccessToken, project), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        foreach (var outcome in new[] { "signed", "public", "none", "failed" })
        {
            Assert.Contains($"orvano.storage.row_links outcome={outcome}", measured);
        }

        Assert.Contains("orvano.storage.row_files.deleted outcome=deleted", measured);
    }
}
