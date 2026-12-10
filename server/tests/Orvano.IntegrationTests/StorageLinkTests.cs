using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Signed links and public plain links (spec 0043, AC-10 to AC-15).</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class StorageLinkTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OwnerOnly = new { name = "private", rules = new { read = L("owner"), create = L("users"), update = L("owner"), delete = L("owner") } };

    private static string[] L(params string[] items) => items;

    private static ManualClock Now() => new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    [Fact]
    public async Task A_signed_link_serves_its_file_with_no_credential_until_it_expires()
    {
        var clock = Now();
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var file = await StoragePermissionsTests.UploadAsUserAsync(client, a.AccessToken, project, "private", "a.png");
        var id = file.GetProperty("id").GetString()!;
        var before = await StorageOutboxAsync(owner, project);

        using var signing = await client.SendAsync(Files(HttpMethod.Get, $"private/files/{id}/url?expires_in=600", a.AccessToken, project), Cancel);
        var signed = await JsonAsync(signing, HttpStatusCode.OK, Cancel);
        Assert.Equal("no-store", signing.Headers.CacheControl?.ToString());
        var url = signed.GetProperty("url").GetString()!;
        var expires = clock.GetUtcNow().ToUnixTimeSeconds() + 600;
        Assert.Matches($"^{OrvanoAppFactory.TestPublicUrl}/v1/storage/files/{project}/private/{id}\\?expires={expires}&signature=[A-Za-z0-9_-]{{43}}$", url);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(expires), signed.GetProperty("expires_at").GetDateTimeOffset());

        // Signing writes nothing.
        Assert.Equal(before, await StorageOutboxAsync(owner, project));

        using (var served = await client.GetAsync(PathOf(url), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync(Cancel));
            Assert.True(served.Headers.CacheControl is { Private: true, NoCache: true, Public: false }, served.Headers.CacheControl?.ToString());
            Assert.Equal("cross-origin", Assert.Single(served.Headers.GetValues("Cross-Origin-Resource-Policy")));
            Assert.Equal("no-referrer", Assert.Single(served.Headers.GetValues("Referrer-Policy")));
            Assert.Equal("attachment; filename=\"a.png\"; filename*=UTF-8''a.png", Assert.Single(served.Content.Headers.GetValues("Content-Disposition")));
        }

        // A garbage bearer token and a session cookie sent with the link change nothing.
        var noisy = new HttpRequestMessage(HttpMethod.Get, PathOf(url));
        noisy.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "ora_garbage");
        noisy.Headers.Add("Cookie", "__Host-orvano_session=garbage");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(ContractCheck.Skip(noisy), Cancel)).StatusCode);

        // Past its expiry the link answers 403 storage.url_expired.
        clock.Advance(TimeSpan.FromSeconds(600));
        await ProblemAsync(await client.GetAsync(PathOf(url), Cancel), HttpStatusCode.Forbidden, "storage.url_expired");
    }

    [Fact]
    public async Task A_link_cannot_be_moved_to_another_file_bucket_or_project_nor_forged_or_extended()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly);
        await client.CreateBucketAsync(admin, project, new { name = "other", rules = new { read = L("owner"), create = L("users") } });
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var aId = (await StoragePermissionsTests.UploadAsUserAsync(client, a.AccessToken, project, "private", "a.png")).GetProperty("id").GetString()!;
        var bId = (await StoragePermissionsTests.UploadAsUserAsync(client, b.AccessToken, project, "private", "b.png")).GetProperty("id").GetString()!;
        var (otherProject, _) = await client.StorageProjectAsync(admin, OwnerOnly, name: "Other");
        var url = await client.SignUrlAsync(b.AccessToken, project, "private", bId);
        var path = PathOf(url);
        var query = new Uri(url).Query;
        var expires = long.Parse(System.Web.HttpUtility.ParseQueryString(query)["expires"]!, System.Globalization.CultureInfo.InvariantCulture);
        var signature = System.Web.HttpUtility.ParseQueryString(query)["signature"]!;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path, Cancel)).StatusCode);

        string[] refused =
        [
            path.Replace(bId, aId, StringComparison.Ordinal),
            path.Replace("/private/", "/other/", StringComparison.Ordinal),
            path.Replace(project, otherProject, StringComparison.Ordinal),
            path.Replace($"expires={expires}", $"expires={expires + 1}", StringComparison.Ordinal),
            path.Replace($"expires={expires}", $"expires={expires - 1}", StringComparison.Ordinal),
            path.Replace(signature, Flip(signature), StringComparison.Ordinal),
            path.Replace(signature, signature[..42], StringComparison.Ordinal),
            path.Replace(signature, signature + "=", StringComparison.Ordinal),
            path.Replace(signature, "+" + signature[1..], StringComparison.Ordinal),
            path.Replace(signature, "%20" + signature[1..], StringComparison.Ordinal),
            path.Replace(signature, signature[..^1] + SpareBitsTwin(signature[^1]), StringComparison.Ordinal),
            path + "&utm_source=mail",
            path + $"&expires={expires}",
            path.Replace($"expires={expires}", $"expires=0{expires}", StringComparison.Ordinal),
            path.Replace($"expires={expires}", "expires=99999999999", StringComparison.Ordinal),
            path.Replace($"&signature={signature}", "", StringComparison.Ordinal),
            path.Replace(project, "prj_nope", StringComparison.Ordinal),
            $"/v1/storage/files/{project}/private/{bId}",
        ];
        foreach (var bad in refused)
        {
            var problem = await ProblemAsync(await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, bad)), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
            Assert.StartsWith("The bucket has no file with the ID", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }

        // B cannot sign A's file, and a past expiry answers 403 before any lookup.
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"private/files/{aId}/url", b.AccessToken, project), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, $"/v1/storage/files/prj_nope/x/y?expires=1000&signature={signature}")), Cancel),
            HttpStatusCode.Forbidden, "storage.url_expired");
    }

    [Fact]
    public async Task Replacing_or_deleting_a_file_voids_its_links_and_a_rename_or_owner_move_does_not()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var id = (await StoragePermissionsTests.UploadAsUserAsync(client, a.AccessToken, project, "private", "a.png")).GetProperty("id").GetString()!;
        var url = await client.SignUrlAsync(a.AccessToken, project, "private", id);

        await JsonAsync(await client.SendAsync(Files(HttpMethod.Patch, $"private/files/{id}", key, project, new { name = "renamed.png", owner_id = b.UserId }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(PathOf(url), Cancel)).StatusCode);

        await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, $"private/files/{id}/content", key, project, content: Form(Encoding.UTF8.GetBytes("new"), "x.txt", "text/plain")), Cancel),
            HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.GetAsync(PathOf(url), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");

        var fresh = await client.SignUrlAsync(key, project, "private", id);
        Assert.Equal("new", await client.GetStringAsync(PathOf(fresh), Cancel));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Files(HttpMethod.Delete, $"private/files/{id}", key, project), Cancel)).StatusCode);
        await ProblemAsync(await client.GetAsync(PathOf(fresh), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
    }

    [Fact]
    public async Task Public_buckets_serve_plain_links_and_private_ones_do_not()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "avatars", @public = true, rules = new { read = L("owner"), create = L("users") } });
        await client.CreateBucketAsync(admin, project, new { name = "photos" });
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var id = (await StoragePermissionsTests.UploadAsUserAsync(client, a.AccessToken, project, "avatars", "a.png")).GetProperty("id").GetString()!;
        var plain = $"/v1/storage/files/{project}/avatars/{id}";

        // public ignores the owner rule for plain links only: B still cannot list, get or sign A's file.
        using (var served = await client.GetAsync(plain, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.True(served.Headers.CacheControl is { Public: true, NoCache: true, Private: false }, served.Headers.CacheControl?.ToString());
            Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync(Cancel));
        }

        Assert.Empty(await StoragePermissionsTests.ListIdsAsync(client, b.AccessToken, project, "avatars"));
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"avatars/files/{id}", b.AccessToken, project), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"avatars/files/{id}/url", b.AccessToken, project), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");

        // A plain link to a private bucket's file, a missing file and a bad signature on a public bucket are all 404.
        var privateId = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString()!;
        await ProblemAsync(await client.GetAsync($"/v1/storage/files/{project}/photos/{privateId}", Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await ProblemAsync(await client.GetAsync($"/v1/storage/files/{project}/avatars/{privateId}", Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        var signed = await client.SignUrlAsync(a.AccessToken, project, "avatars", id);
        await ProblemAsync(await client.GetAsync(PathOf(signed)[..^4] + "AAAA", Cancel), HttpStatusCode.NotFound, "storage.file_not_found");

        // Turning public off stops plain links at once; signed links keep working.
        await JsonAsync(await client.SendAsync(Console(HttpMethod.Patch, "/avatars", admin, project, new { @public = false }), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.GetAsync(plain, Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(PathOf(signed), Cancel)).StatusCode);

        // Serving writes nothing.
        Assert.DoesNotContain(await StorageOutboxAsync(owner, project), e => e.StartsWith("storage.file.updated", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("page.html", "text/html", "<html><script>alert(1)</script></html>")]
    [InlineData("logo.svg", "image/svg+xml", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>")]
    public async Task Html_and_svg_served_by_link_stay_attachments_under_the_sandbox_csp(string fileName, string type, string body)
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "site", @public = true });
        var id = (await client.UploadAsync(key, project, Encoding.UTF8.GetBytes(body), fileName, type, bucket: "site")).GetProperty("id").GetString()!;

        foreach (var path in new[] { $"/v1/storage/files/{project}/site/{id}", PathOf(await client.SignUrlAsync(key, project, "site", id)) })
        {
            using var served = await client.GetAsync(path, Cancel);
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.StartsWith("attachment;", Assert.Single(served.Content.Headers.GetValues("Content-Disposition")), StringComparison.Ordinal);
            Assert.Equal("nosniff", Assert.Single(served.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("default-src 'none'; sandbox; frame-ancestors 'none'", Assert.Single(served.Headers.GetValues("Content-Security-Policy")));
        }
    }

    [Fact]
    public async Task A_link_answers_ranges_and_if_none_match_after_its_check()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString()!;
        var path = PathOf(await client.SignUrlAsync(key, project, "photos", id));

        var ranged = new HttpRequestMessage(HttpMethod.Get, path);
        ranged.Headers.Range = new RangeHeaderValue(0, 3);
        using var part = await client.SendAsync(ranged, Cancel);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(Png[..4], await part.Content.ReadAsByteArrayAsync(Cancel));

        var cached = new HttpRequestMessage(HttpMethod.Get, path);
        cached.Headers.IfNoneMatch.Add(new EntityTagHeaderValue($"\"{Sha256(Png)}\""));
        Assert.Equal(HttpStatusCode.NotModified, (await client.SendAsync(cached, Cancel)).StatusCode);

        // A wrong signature never reaches the cache check.
        var forged = new HttpRequestMessage(HttpMethod.Get, path[..^4] + "AAAA");
        forged.Headers.IfNoneMatch.Add(new EntityTagHeaderValue($"\"{Sha256(Png)}\""));
        await ProblemAsync(await client.SendAsync(forged, Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
    }

    [Fact]
    public async Task Signing_checks_its_lifetime_and_goes_by_scope_for_keys_and_agents()
    {
        var clock = Now();
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString()!;
        var (_, writeOnly) = await KeyTestSupport.CreateKeyAsync(client, admin, project, Cancel, [ApiScopes.StorageWrite]);
        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead]);
        var (_, boss) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead, "admin"]);

        var byDefault = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/url", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(clock.GetUtcNow().AddHours(1), byDefault.GetProperty("expires_at").GetDateTimeOffset());
        var longest = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/url?expires_in=604800", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(clock.GetUtcNow().AddDays(7), longest.GetProperty("expires_at").GetDateTimeOffset());
        foreach (var bad in new[] { "0", "604801", "-5" })
        {
            var problem = await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/url?expires_in={bad}", key, project), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("out_of_range", problem.GetProperty("errors")[0].GetProperty("code").GetString());
        }

        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(Files(HttpMethod.Get, $"photos/files/{id}/url?expires_in=1.5", key, project)), Cancel),
            HttpStatusCode.BadRequest, "request.invalid");

        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/url", writeOnly, project), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");

        // An agent without admin is a guest under the bucket's empty rules; one with admin signs.
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/storage/buckets/photos/files/{id}/url", reader, project), Cancel),
            HttpStatusCode.NotFound, "storage.bucket_not_found");
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/storage/buckets/photos/files/{id}/url", boss, project), Cancel), HttpStatusCode.OK, Cancel);

        // The console twin signs for a viewer.
        await JsonAsync(await client.SendAsync(Console(HttpMethod.Get, $"/photos/files/{id}/url?expires_in=60", admin, project), Cancel), HttpStatusCode.OK, Cancel);
    }

    [Fact]
    public async Task A_bucket_named_files_keeps_its_routes_beside_the_link_route()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "files", @public = true });
        var id = (await client.UploadAsync(key, project, Png, bucket: "files")).GetProperty("id").GetString()!;

        Assert.Single((await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, "files/files", key, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("data").EnumerateArray());
        await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"files/files/{id}", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(Png, await (await client.SendAsync(Files(HttpMethod.Get, $"files/files/{id}/content", key, project), Cancel)).Content.ReadAsByteArrayAsync(Cancel));
        Assert.Equal(Png, await client.GetByteArrayAsync($"/v1/storage/files/{project}/files/{id}", Cancel));
    }

    [Fact]
    public async Task Links_count_in_their_own_rate_limit_tier_per_address()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Api:RateLimits:FileUrls"] = "2", ["Api:RateLimits:Anonymous"] = "1000" },
            clock: Now());
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "pub", @public = true });
        var id = (await client.UploadAsync(key, project, Png, bucket: "pub")).GetProperty("id").GetString()!;
        const string Peer = "203.0.113.43";

        for (var i = 0; i < 2; i++)
        {
            using var ok = await client.SendAsync(Anonymous(HttpMethod.Get, $"/v1/storage/files/{project}/pub/{id}", null, peer: Peer), Cancel);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("2", ok.Headers.GetValues("RateLimit-Limit").Single());
        }

        await ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Get, $"/v1/storage/files/{project}/pub/{id}", null, peer: Peer), Cancel),
            HttpStatusCode.TooManyRequests, "rate_limit.exceeded");

        // The address's anonymous API budget is untouched, and another address has its own link budget.
        using var api = await client.SendAsync(Anonymous(HttpMethod.Get, "/v1/storage/pub/files", project, peer: Peer), Cancel);
        Assert.Equal("1000", api.Headers.GetValues("RateLimit-Limit").Single());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Anonymous(HttpMethod.Get, $"/v1/storage/files/{project}/pub/{id}", null, peer: "203.0.113.44"), Cancel)).StatusCode);
    }

    [Fact]
    public async Task No_log_line_holds_a_signature_and_a_deleted_projects_link_is_not_found()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString()!;
        var url = await client.SignUrlAsync(key, project, "photos", id);
        var signature = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["signature"]!;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(PathOf(url), Cancel)).StatusCode);
        await ProblemAsync(await client.GetAsync(PathOf(url)[..^4] + "AAAA", Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        Assert.DoesNotContain(signature, host.Logs.AllText, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await ProblemAsync(await client.GetAsync(PathOf(url), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
    }

    // The last of 43 base64url characters holds 2 spare bits; this character differs only in them, so it decodes to the
    // same bytes and must still be refused (one spelling per link), with a 404 and never a 500.
    private static char SpareBitsTwin(char last)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var index = Alphabet.IndexOf(last, StringComparison.Ordinal);
        return Alphabet[(index & ~0b11) | ((index + 1) & 0b11)];
    }

    private static string Flip(string signature) => (signature[0] == 'A' ? "B" : "A") + signature[1..];
}
