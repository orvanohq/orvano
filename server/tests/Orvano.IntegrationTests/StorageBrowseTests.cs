using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Ids;
using SkiaSharp;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary><c>bucket_file.browse</c> (spec 0052, AC-1 to AC-5): folders by prefix, paging, thumbnails and who may browse.</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class StorageBrowseTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Owner = ["owner"];

    private static readonly object OwnerOnly = new { name = "photos", rules = new { read = Owner, create = new[] { "users" }, update = Owner, delete = Owner } };

    private static string Browse(string query = "") => "/photos/browse" + (query.Length == 0 ? "" : "?" + query);

    private static async Task<JsonElement> BrowseAsync(HttpClient client, TestSession session, string project, string query = "") =>
        await JsonAsync(await client.SendAsync(Console(HttpMethod.Get, Browse(query), session, project), Cancel), HttpStatusCode.OK, Cancel);

    private static List<string> Entries(JsonElement page) =>
        [.. page.GetProperty("data").EnumerateArray().Select(e => $"{e.GetProperty("kind").GetString()} {e.GetProperty("name").GetString()} {e.GetProperty("path").GetString()}")];

    private static string Q(string text) => Uri.EscapeDataString(text);

    // covers: AC-1, AC-2
    [Fact]
    public async Task A_level_mixes_folders_and_files_by_path_and_writes_nothing()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        foreach (var name in new[] { "a", "a/b", "a/photos/x.png", "a/photos/y.png", "a/photos0", "a/photosé.png", "a_b", "a%c" })
        {
            await client.UploadAsync(key, project, Png, name: name);
        }

        var before = await StorageOutboxAsync(owner, project);
        var beforeAudit = await StorageAuditAsync(owner, project);
        using (var response = await client.SendAsync(Console(HttpMethod.Get, Browse(), admin, project), Cancel))
        {
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            var root = await JsonAsync(response, HttpStatusCode.OK, Cancel);
            // The file a and the folder a/ are both there, told apart by kind; % (0x25) and _ (0x5F) sort as plain bytes around /.
            Assert.Equal(["file a a", "file a%c a%c", "folder a a/", "file a_b a_b"], Entries(root));
            Assert.Equal(JsonValueKind.Null, root.GetProperty("next_cursor").ValueKind);
            var folder = root.GetProperty("data")[2];
            Assert.Equal(JsonValueKind.Null, folder.GetProperty("file").ValueKind);
            Assert.Equal(JsonValueKind.Null, folder.GetProperty("thumbnail_url").ValueKind);
            Assert.Equal(JsonValueKind.Null, folder.GetProperty("thumbnail_expires_at").ValueKind);

            // A file entry carries the file exactly as bucket_file.get answers it.
            var file = root.GetProperty("data")[0].GetProperty("file");
            var got = await JsonAsync(await client.SendAsync(Console(HttpMethod.Get, $"/photos/files/{file.GetProperty("id").GetString()}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
            Assert.Equal(got.GetRawText(), file.GetRawText());
        }

        // One level down: the multibyte name right after the folder, and a0 after a/ in byte order.
        Assert.Equal(["file b a/b", "folder photos a/photos/", "file photos0 a/photos0", "file photosé.png a/photosé.png"],
            Entries(await BrowseAsync(client, admin, project, "prefix=" + Q("a/"))));
        Assert.Equal(["file x.png a/photos/x.png", "file y.png a/photos/y.png"], Entries(await BrowseAsync(client, admin, project, "prefix=" + Q("a/photos/"))));

        // A partial prefix keeps the names after its last slash, and matches literally.
        Assert.Equal(["folder photos a/photos/", "file photos0 a/photos0", "file photosé.png a/photosé.png"],
            Entries(await BrowseAsync(client, admin, project, "prefix=" + Q("a/ph"))));
        Assert.Equal(["file a%c a%c"], Entries(await BrowseAsync(client, admin, project, "prefix=" + Q("a%"))));
        Assert.Equal(["file a_b a_b"], Entries(await BrowseAsync(client, admin, project, "prefix=" + Q("a_"))));
        Assert.Empty(Entries(await BrowseAsync(client, admin, project, "prefix=" + Q("nothing/"))));

        // Browsing wrote nothing.
        Assert.Equal(before, await StorageOutboxAsync(owner, project));
        Assert.Equal(beforeAudit, await StorageAuditAsync(owner, project));

        // A bucket the project does not have, and the checked parameters.
        await ProblemAsync(await client.SendAsync(Console(HttpMethod.Get, "/nosuch/browse", admin, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
        var tooLong = await ProblemAsync(await client.SendAsync(Console(HttpMethod.Get, Browse("prefix=" + new string('x', 1025)), admin, project), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Contains("too_long", tooLong.GetRawText(), StringComparison.Ordinal);
        foreach (var size in new[] { "15", "513" })
        {
            var outOfRange = await ProblemAsync(await client.SendAsync(Console(HttpMethod.Get, Browse("thumbnail=" + size), admin, project), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Contains("out_of_range", outOfRange.GetRawText(), StringComparison.Ordinal);
        }

        await ProblemAsync(await client.SendAsync(Console(HttpMethod.Get, Browse("limit=0"), admin, project), Cancel), HttpStatusCode.BadRequest, "pagination.limit_invalid");
        await ProblemAsync(await client.SendAsync(Console(HttpMethod.Get, Browse("limit=201"), admin, project), Cancel), HttpStatusCode.BadRequest, "pagination.limit_invalid");
    }

    // covers: AC-3, AC-5
    [Fact]
    public async Task A_folder_of_5000_files_is_one_step_and_pages_cross_long_names()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.StorageProjectAsync(admin);
        var (other, _) = await client.StorageProjectAsync(admin, name: "Other");
        var longName = new string('y', 1024);
        await PlantAsync(owner, project, [.. Enumerable.Range(0, 5000).Select(i => $"big/{i:D5}"), "r1", "r2", "r3", longName, "z"]);
        await PlantAsync(owner, other, ["leak", "big/leak", "q/leak"]);

        // The root page answers the folder and every root file at once, however many files the folder holds.
        Assert.Equal(["folder big big/", "file r1 r1", "file r2 r2", "file r3 r3", $"file {longName} {longName}", "file z z"],
            Entries(await BrowseAsync(client, admin, project)));

        // Pages of two: the cursor after a folder skips it, and the one after a 1,024 byte name still fits.
        var first = await BrowseAsync(client, admin, project, "limit=2");
        Assert.Equal(["folder big big/", "file r1 r1"], Entries(first));
        var cursor = first.GetProperty("next_cursor").GetString()!;
        var second = await BrowseAsync(client, admin, project, "limit=2&cursor=" + Q(cursor));
        Assert.Equal(["file r2 r2", "file r3 r3"], Entries(second));
        var third = await BrowseAsync(client, admin, project, "limit=2&cursor=" + Q(second.GetProperty("next_cursor").GetString()!));
        Assert.Equal([$"file {longName} {longName}", "file z z"], Entries(third));
        Assert.Equal(JsonValueKind.Null, third.GetProperty("next_cursor").ValueKind);
        var atLong = await BrowseAsync(client, admin, project, "limit=1&cursor=" + Q(second.GetProperty("next_cursor").GetString()!));
        Assert.Equal([$"file {longName} {longName}"], Entries(atLong));
        Assert.Equal(["file z z"], Entries(await BrowseAsync(client, admin, project, "limit=1&cursor=" + Q(atLong.GetProperty("next_cursor").GetString()!))));

        // A cursor is bound to its bucket, prefix and thumbnail size.
        await client.CreateBucketAsync(admin, project, new { name = "second" });
        await ProblemAsync(await client.SendAsync(Console(HttpMethod.Get, "/second/browse?limit=2&cursor=" + Q(cursor), admin, project), Cancel), HttpStatusCode.BadRequest, "pagination.cursor_invalid");
        await ProblemAsync(await client.SendAsync(Console(HttpMethod.Get, Browse("limit=2&thumbnail=64&cursor=" + Q(cursor)), admin, project), Cancel), HttpStatusCode.BadRequest, "pagination.cursor_invalid");
        await ProblemAsync(await client.SendAsync(Console(HttpMethod.Get, Browse("limit=2&cursor=garbage"), admin, project), Cancel), HttpStatusCode.BadRequest, "pagination.cursor_invalid");

        // Inside the folder: every file once, in order, 200 at a time.
        var names = new List<string>();
        string? next = null;
        do
        {
            var page = await BrowseAsync(client, admin, project, "prefix=big%2F&limit=200" + (next is null ? "" : "&cursor=" + Q(next)));
            names.AddRange(page.GetProperty("data").EnumerateArray().Select(e => e.GetProperty("name").GetString()!));
            next = page.GetProperty("next_cursor").GetString();
        }
        while (next is not null);
        Assert.Equal([.. Enumerable.Range(0, 5000).Select(i => $"{i:D5}")], names);

        // The other project's bucket of the same name stays apart both ways.
        Assert.Equal(["folder big big/", "file leak leak", "folder q q/"], Entries(await BrowseAsync(client, admin, other)));
    }

    // covers: AC-3
    [Fact]
    public async Task A_file_deleted_while_a_page_is_read_never_ends_the_list_early()
    {
        var delete = new DeleteBeforeFiles();
        var (host, owner, admin) = await StartAsync(postgres, Cancel, null, services =>
            services.ConfigureDbContext<StorageDbContext>(options => options.AddInterceptors(delete)));
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.StorageProjectAsync(admin);
        await PlantAsync(owner, project, ["a", "b", "c", "d", "e"]);

        // b goes away after the walk found a, b and c, and before their rows are read.
        delete.Next = () => ExecuteAsync(owner, "DELETE FROM storage.files WHERE name = 'b' AND project_id = $1", Cancel, ProjectId.Parse(project, null).Value);
        var names = new List<string>();
        string? next = null;
        do
        {
            var page = await BrowseAsync(client, admin, project, "limit=2" + (next is null ? "" : "&cursor=" + Q(next)));
            names.AddRange(page.GetProperty("data").EnumerateArray().Select(e => e.GetProperty("name").GetString()!));
            next = page.GetProperty("next_cursor").GetString();
        }
        while (next is not null);

        Assert.Null(delete.Next);
        Assert.Equal(["a", "c", "d", "e"], names.Where(n => n != "b"));
    }

    // covers: AC-4
    [Fact]
    public async Task Images_get_a_signed_webp_thumbnail_equal_to_sign_url_and_nothing_else_does()
    {
        var measured = new ConcurrentBag<long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.storage.urls.signed")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => measured.Add(value));
        listener.Start();

        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(1_800_000_123));
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var image = (await client.UploadAsync(key, project, ImageTestSupport.Image(200, 100, SKEncodedImageFormat.Png), name: "pics/cat.png")).GetProperty("id").GetString()!;
        await client.UploadAsync(key, project, "hello"u8.ToArray(), "notes.txt", "text/plain", name: "pics/notes.txt");
        await client.UploadAsync(key, project, Png, name: "pics/deep/a.png");

        // Without thumbnail, no links.
        foreach (var entry in (await BrowseAsync(client, admin, project, "prefix=pics%2F")).GetProperty("data").EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("thumbnail_url").ValueKind);
        }

        var signedBefore = measured.Count;
        var page = await BrowseAsync(client, admin, project, "prefix=pics%2F&thumbnail=64");
        var entries = page.GetProperty("data").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        Assert.Equal(JsonValueKind.Null, entries["deep"].GetProperty("thumbnail_url").ValueKind);
        Assert.Equal(JsonValueKind.Null, entries["notes.txt"].GetProperty("thumbnail_url").ValueKind);
        Assert.Equal(JsonValueKind.Null, entries["notes.txt"].GetProperty("thumbnail_expires_at").ValueKind);
        var url = entries["cat.png"].GetProperty("thumbnail_url").GetString()!;
        Assert.True(measured.Count > signedBefore);

        // Now plus one hour, rounded down to 5 minutes.
        var expires = (1_800_000_123 + 3600) / 300 * 300;
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(expires), entries["cat.png"].GetProperty("thumbnail_expires_at").GetDateTimeOffset());
        Assert.StartsWith($"{OrvanoAppFactory.TestPublicUrl}/v1/storage/files/{project}/photos/{image}?", url, StringComparison.Ordinal);

        // The same link sign_url makes for those parameters and that expiry.
        var signed = await JsonAsync(await client.SendAsync(Console(HttpMethod.Get,
            $"/photos/files/{image}/url?w=64&h=64&fit=cover&format=webp&q=75&expires_in={expires - 1_800_000_123}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(signed.GetProperty("url").GetString(), url);

        // Browsing again a minute later gives the same link.
        clock.Advance(TimeSpan.FromMinutes(1));
        var again = await BrowseAsync(client, admin, project, "prefix=pics%2F&thumbnail=64");
        Assert.Contains(again.GetProperty("data").EnumerateArray(), e => e.GetProperty("thumbnail_url").GetString() == url);

        // file.serve answers it as a 64 by 64 WebP; any changed parameter is refused.
        using (var served = await client.GetAsync(PathOf(url), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal((SKEncodedImageFormat.Webp, 64, 64), ImageTestSupport.Read(await served.Content.ReadAsByteArrayAsync(Cancel)));
        }

        foreach (var (from, to) in new[] { ("w=64", "w=65"), ("fit=cover", "fit=contain"), ("q=75", "q=76"), ("format=webp", "format=png") })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(PathOf(url).Replace(from, to, StringComparison.Ordinal), Cancel)).StatusCode);
        }
    }

    // covers: AC-4
    [Fact]
    public async Task The_box_is_capped_by_the_output_limit_and_off_transforms_sign_nothing()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:Transforms:MaxOutputDimension"] = "32" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.UploadAsync(key, project, ImageTestSupport.Image(100, 100, SKEncodedImageFormat.Png), name: "cat.png");
        var url = (await BrowseAsync(client, admin, project, "thumbnail=256")).GetProperty("data")[0].GetProperty("thumbnail_url").GetString()!;
        Assert.Contains("w=32&h=32", url, StringComparison.Ordinal);

        var (off, _, offAdmin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:Transforms:Enabled"] = "false" });
        await using var _o = off;
        using var offClient = off.Client();
        var (offProject, offKey) = await offClient.StorageProjectAsync(offAdmin);
        await offClient.UploadAsync(offKey, offProject, Png, name: "cat.png");
        var entry = (await BrowseAsync(offClient, offAdmin, offProject, "thumbnail=64")).GetProperty("data")[0];
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("thumbnail_url").ValueKind);
    }

    // covers: AC-5
    [Fact]
    public async Task Every_member_browses_and_every_other_caller_gets_what_a_member_only_endpoint_answers()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly, name: "Private");
        await client.UploadAsync(key, project, Png, name: "secret.png");
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, email: "viewer@example.com");
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel, email: "developer@example.com");
        var (leaverMember, leaver) = await host.JoinAsync(admin, "developer", Cancel, email: "leaver@example.com");

        // Every role sees the file, whatever the bucket's rules say.
        foreach (var session in new[] { viewer, developer, admin })
        {
            Assert.Equal(["file secret.png secret.png"], Entries(await BrowseAsync(client, session, project)));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{leaverMember}", admin), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(Console(HttpMethod.Get, Browse(), leaver, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/storage/buckets/photos/browse", admin, ProjectId.New().ToString()), Cancel),
            HttpStatusCode.NotFound, "project.not_found");

        // Keys, end users and agents get what sql_query.run (management, no agent mark) answers them.
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["admin"]);
        var sql = new { sql = "SELECT 1" };
        var callers = new (Func<HttpRequestMessage> Browse, Func<HttpRequestMessage> Sql)[]
        {
            (() => WithKey(HttpMethod.Get, "/v1/storage/buckets/photos/browse", key), () => WithKey(HttpMethod.Post, "/v1/db/default/sql", key, json: sql)),
            (() => WithUser(HttpMethod.Get, "/v1/storage/buckets/photos/browse", user.AccessToken, project), () => WithUser(HttpMethod.Post, "/v1/db/default/sql", user.AccessToken, project, sql)),
            (() => AsAgent(HttpMethod.Get, "/v1/storage/buckets/photos/browse", agent, project), () => AsAgent(HttpMethod.Post, "/v1/db/default/sql", agent, project, sql)),
        };
        foreach (var (browse, run) in callers)
        {
            using var expected = await client.SendAsync(run(), Cancel);
            using var actual = await client.SendAsync(browse(), Cancel);
            Assert.Equal(expected.StatusCode, actual.StatusCode);
            Assert.Equal(await CodeAsync(expected), await CodeAsync(actual));
        }

        var anonymous = new HttpRequestMessage(HttpMethod.Get, "/v1/storage/buckets/photos/browse");
        anonymous.Headers.Add("Orvano-Project", project);
        await ProblemAsync(await client.SendAsync(anonymous, Cancel), HttpStatusCode.Unauthorized, "auth.required");

        // Not on the client surface.
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(ContractCheck.Skip(Files(HttpMethod.Get, "photos/browse", key, project)), Cancel)).StatusCode);
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return text.Length == 0 ? null : JsonDocument.Parse(text).RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    /// <summary>Plants file rows straight into the photos bucket on the owner login (no wall without FORCE), with no blobs.</summary>
    private static Task PlantAsync(string owner, string project, string[] names) =>
        ExecuteAsync(owner, """
            INSERT INTO storage.files (id, project_id, bucket_id, name, size, mime_type, sha256, blob_id, created_at, updated_at)
            SELECT gen_random_uuid(), b.project_id, b.id, n, 1, 'application/octet-stream', sha256(convert_to(n, 'UTF8')), gen_random_uuid(), now(), now()
            FROM storage.buckets b, unnest($2::text[]) AS n
            WHERE b.project_id = $1 AND b.name = 'photos'
            """, Cancel, ProjectId.Parse(project, null).Value, names);

    /// <summary>Runs <see cref="Next"/> once, just before the context reads file rows by their IDs.</summary>
    private sealed class DeleteBeforeFiles : DbCommandInterceptor
    {
        public Func<Task>? Next { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Next is { } next && command.CommandText.Contains("FROM storage.files", StringComparison.Ordinal))
            {
                Next = null;
                await next();
            }

            return result;
        }
    }
}
