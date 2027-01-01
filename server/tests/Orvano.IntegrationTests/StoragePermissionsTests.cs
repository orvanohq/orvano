using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Bucket rules and the owner rule on files (spec 0043, AC-1 to AC-9, AC-17).</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class StoragePermissionsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OwnerOnly = new { name = "private", rules = new { read = L("owner"), create = L("users"), update = L("owner"), delete = L("owner") } };

    [Fact]
    public async Task Rules_are_set_on_create_merged_on_update_normalized_and_recorded()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.StorageProjectAsync(admin);

        var made = await client.CreateBucketAsync(admin, project, new { name = "docs", rules = new { read = L("label:staff", "owner", "users"), create = L("users") } });
        Assert.Equal("""{"read":["users","owner","label:staff"],"create":["users"],"update":[],"delete":[]}""", made.GetProperty("rules").GetRawText());

        // A left out list keeps its value, [] empties one, and the merged result is answered.
        var changed = await JsonAsync(await client.SendAsync(Console(HttpMethod.Patch, "/docs", admin, project, new { rules = new { delete = L("owner"), create = L() } }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("""{"read":["users","owner","label:staff"],"create":[],"update":[],"delete":["owner"]}""", changed.GetProperty("rules").GetRawText());

        // The same rules again change nothing and write nothing.
        var before = await StorageOutboxAsync(owner, project);
        var same = await JsonAsync(await client.SendAsync(Console(HttpMethod.Patch, "/docs", admin, project, new { rules = new { read = L("owner", "users", "label:staff") } }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal(changed.GetProperty("updated_at").GetString(), same.GetProperty("updated_at").GetString());
        Assert.Equal(before, await StorageOutboxAsync(owner, project));

        // A bucket made without rules has four empty lists.
        var plain = await client.CreateBucketAsync(admin, project, new { name = "plain" });
        Assert.Equal("""{"read":[],"create":[],"update":[],"delete":[]}""", plain.GetProperty("rules").GetRawText());

        var created = (await StoragePayloadsAsync(owner, project, "bucket.created")).First(p => p.GetProperty("name").GetString() == "docs");
        Assert.True(JsonElement.DeepEquals(made.GetProperty("rules"), created.GetProperty("rules")), created.GetProperty("rules").GetRawText());
        var updated = Assert.Single(await StoragePayloadsAsync(owner, project, "bucket.updated"));
        Assert.True(JsonElement.DeepEquals(changed.GetProperty("rules"), updated.GetProperty("rules")), updated.GetProperty("rules").GetRawText());
        var diff = Assert.Single(await TenancyTestHelpers.ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'bucket.updated' AND project_id = $1", Cancel,
            Wire.Ids.ProjectId.Parse(project, null).Value));
        Assert.Contains("\"rules\"", diff, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bad_rules_answer_field_errors_and_write_nothing()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.StorageProjectAsync(admin);

        var problem = await ProblemAsync(await client.SendAsync(Console(HttpMethod.Post, "", admin, project,
            new { name = "bad", rules = new { read = L("users", "users", "nobody"), update = L("owner") } }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        var fields = problem.GetProperty("errors").EnumerateArray().Select(e => $"{e.GetProperty("field").GetString()} {e.GetProperty("code").GetString()}").ToList();
        Assert.Contains("rules.read[1] duplicate", fields);
        Assert.Contains("rules.read[2] invalid_value", fields);

        problem = await ProblemAsync(await client.SendAsync(Console(HttpMethod.Post, "", admin, project,
            new { name = "bad", rules = new { update = L("owner") } }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("rules.update", problem.GetProperty("errors")[0].GetProperty("field").GetString());
        Assert.Equal("needs_read", problem.GetProperty("errors")[0].GetProperty("code").GetString());

        // needs_read is judged on the merged result: emptying read under a delete rule is refused.
        await client.CreateBucketAsync(admin, project, new { name = "docs", rules = new { read = L("owner"), delete = L("owner") } });
        problem = await ProblemAsync(await client.SendAsync(Console(HttpMethod.Patch, "/docs", admin, project, new { rules = new { read = L() } }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("rules.delete", problem.GetProperty("errors")[0].GetProperty("field").GetString());

        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(Console(HttpMethod.Patch, "/docs", admin, project, new { rules = new { list = L("users") } })), Cancel),
            HttpStatusCode.BadRequest, "request.unknown_field");
        Assert.DoesNotContain("bucket.updated -", await StorageOutboxAsync(owner, project));
    }

    [Fact]
    public async Task An_agent_without_admin_cannot_open_a_bucket_and_one_with_admin_can()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.StorageProjectAsync(admin);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead, ApiScopes.StorageWrite]);
        var (_, boss) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead, ApiScopes.StorageWrite, "admin"]);

        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/storage/buckets", agent, project, new { name = "open", rules = new { read = L("any") } }), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/storage/buckets", agent, project, new { name = "open", @public = true }), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/storage/buckets", agent, project, new { name = "open", @public = true }, dryRun: true), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");

        // Presence alone refuses an update, even one that would change nothing.
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, "/v1/storage/buckets/photos", agent, project, new { @public = false }), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, "/v1/storage/buckets/photos", agent, project, new { rules = new { } }), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");

        // Closed buckets and other fields stay open to it.
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/storage/buckets", agent, project, new { name = "closed", rules = new { } }), Cancel), HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, "/v1/storage/buckets/photos", agent, project, new { max_file_size = 2048 }), Cancel), HttpStatusCode.OK, Cancel);

        var opened = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/storage/buckets", boss, project, new { name = "open", @public = true, rules = new { read = L("users") } }), Cancel),
            HttpStatusCode.Created, Cancel);
        Assert.True(opened.GetProperty("public").GetBoolean());
    }

    [Fact]
    public async Task One_user_cannot_read_list_sign_change_or_delete_another_users_private_file()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);

        var aFile = (await UploadAsUserAsync(client, a.AccessToken, project, "private", "a.png")).GetProperty("id").GetString()!;
        var bFile = await UploadAsUserAsync(client, b.AccessToken, project, "private", "b.png");
        Assert.Equal(b.UserId, bFile.GetProperty("owner_id").GetString());
        var bId = bFile.GetProperty("id").GetString()!;

        // B lists only its own file, and A only its own.
        Assert.Equal([bId], await ListIdsAsync(client, b.AccessToken, project, "private"));
        Assert.Equal([aFile], await ListIdsAsync(client, a.AccessToken, project, "private"));

        // B gets, downloads, signs, changes, replaces and deletes none of A's: every answer is the same 404.
        foreach (var (method, path, content) in new (HttpMethod, string, HttpContent?)[]
        {
            (HttpMethod.Get, $"private/files/{aFile}", null),
            (HttpMethod.Get, $"private/files/{aFile}/content", null),
            (HttpMethod.Get, $"private/files/{aFile}/url", null),
            (HttpMethod.Post, $"private/files/{aFile}/content", Form(Png)),
            (HttpMethod.Delete, $"private/files/{aFile}", null),
        })
        {
            await ProblemAsync(await client.SendAsync(Files(method, path, b.AccessToken, project, content: content), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        }

        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Patch, $"private/files/{aFile}", b.AccessToken, project, new { name = "mine.png" }), Cancel),
            HttpStatusCode.NotFound, "storage.file_not_found");

        // B cannot upload a file owned by A, nor move its own file to A.
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "private/files", b.AccessToken, project, content: Form(Png, ownerId: a.UserId)), Cancel),
            HttpStatusCode.Forbidden, "storage.permission_denied");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Patch, $"private/files/{bId}", b.AccessToken, project, new { owner_id = a.UserId }), Cancel),
            HttpStatusCode.Forbidden, "storage.permission_denied");

        // A still has its file, unchanged.
        var aRead = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"private/files/{aFile}", a.AccessToken, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("a.png", aRead.GetProperty("name").GetString());
        var download = await client.SendAsync(Files(HttpMethod.Get, $"private/files/{aFile}/content", a.AccessToken, project), Cancel);
        Assert.Equal(Png, await download.Content.ReadAsByteArrayAsync(Cancel));

        // A guest sees no bucket at all; A's token in another project is refused.
        foreach (var path in L("private/files", $"private/files/{aFile}", $"private/files/{aFile}/content", $"private/files/{aFile}/url"))
        {
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, path, null, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
        }

        var (otherProject, _) = await client.StorageProjectAsync(admin, OwnerOnly, name: "Other");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"private/files/{aFile}", a.AccessToken, otherProject), Cancel), HttpStatusCode.Forbidden, "project.mismatch");

        // A owns its file and may change and delete it.
        await JsonAsync(await client.SendAsync(Files(HttpMethod.Patch, $"private/files/{aFile}", a.AccessToken, project, new { name = "a2.png" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Files(HttpMethod.Delete, $"private/files/{aFile}", a.AccessToken, project), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_users_bucket_lets_users_read_but_not_change_and_a_label_opens_and_closes_one()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new
        {
            name = "shared",
            rules = new { read = L("users"), create = L("users"), update = L("owner"), delete = L("owner") },
        });
        await client.CreateBucketAsync(admin, project, new { name = "staff", rules = new { read = L("label:staff") } });
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);

        var aFile = (await UploadAsUserAsync(client, a.AccessToken, project, "shared", "a.png")).GetProperty("id").GetString()!;
        await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"shared/files/{aFile}", b.AccessToken, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([aFile], await ListIdsAsync(client, b.AccessToken, project, "shared"));
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Patch, $"shared/files/{aFile}", b.AccessToken, project, new { name = "x.png" }), Cancel),
            HttpStatusCode.Forbidden, "storage.permission_denied");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, $"shared/files/{aFile}/content", b.AccessToken, project, content: Form(Png)), Cancel),
            HttpStatusCode.Forbidden, "storage.permission_denied");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Delete, $"shared/files/{aFile}", b.AccessToken, project), Cancel),
            HttpStatusCode.Forbidden, "storage.permission_denied");

        // A guest under users rules sees the bucket's name but may not list it: there is no rule that names guests.
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, "shared/files", null, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");

        // A label opens staff on the next request, and removing it closes it again.
        var staffFile = (await client.UploadAsync(key, project, Png, bucket: "staff")).GetProperty("id").GetString()!;
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"staff/files/{staffFile}", b.AccessToken, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
        (await client.UpdateUserAsync(key, project, b.UserId, new { labels = L("staff") }, Cancel)).EnsureSuccessStatusCode();
        await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"staff/files/{staffFile}", b.AccessToken, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([staffFile], await ListIdsAsync(client, b.AccessToken, project, "staff"));
        (await client.UpdateUserAsync(key, project, b.UserId, new { labels = L() }, Cancel)).EnsureSuccessStatusCode();
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"staff/files/{staffFile}", b.AccessToken, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
    }

    [Fact]
    public async Task Uploads_follow_the_owner_rule_for_users_guests_agents_and_keys()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "drop", rules = new { read = L("any"), create = L("any") } });
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead, ApiScopes.StorageWrite]);

        var mine = await UploadAsUserAsync(client, a.AccessToken, project, "drop", "a.png", ownerId: a.UserId);
        Assert.Equal(a.UserId, mine.GetProperty("owner_id").GetString());

        var guest = await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, "drop/files", null, project, content: Form(Png)), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal(JsonValueKind.Null, guest.GetProperty("owner_id").ValueKind);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "drop/files", null, project, content: Form(Png, ownerId: a.UserId)), Cancel),
            HttpStatusCode.Forbidden, "storage.permission_denied");

        var byAgent = await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, "drop/files", agent, project, content: Form(Png)), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal(JsonValueKind.Null, byAgent.GetProperty("owner_id").ValueKind);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "drop/files", agent, project, content: Form(Png, ownerId: a.UserId)), Cancel),
            HttpStatusCode.Forbidden, "storage.permission_denied");

        // A malformed owner_id is still a 400; a key may name anyone.
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "drop/files", a.AccessToken, project, content: Form(Png, ownerId: "nobody")), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        var byKey = await client.UploadAsync(key, project, Png, ownerId: a.UserId, bucket: "drop");
        Assert.Equal(a.UserId, byKey.GetProperty("owner_id").GetString());

        // The guest's upload records the anonymous actor.
        var actors = await TenancyTestHelpers.ColumnAsync(owner,
            "SELECT payload->'file'->>'id' || ' ' || coalesce(actor_type, '-') FROM core.outbox_events WHERE project_id = $1 AND type = 'storage.file.created'", Cancel,
            Wire.Ids.ProjectId.Parse(project, null).Value);
        Assert.Contains($"{guest.GetProperty("id").GetString()} anonymous", actors);
    }

    [Fact]
    public async Task A_bucket_the_rules_never_open_to_a_caller_refuses_before_the_body_is_read()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "inbox", rules = new { create = L("users") } });
        await client.CreateBucketAsync(admin, project, new { name = "gallery", rules = new { read = L("users") } });
        var a = await client.SignedInUserAsync(key, project, Cancel);

        // inbox: users may upload but never read; listing is 403, and a file is never visible.
        var dropped = await UploadAsUserAsync(client, a.AccessToken, project, "inbox", "a.png");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, "inbox/files", a.AccessToken, project), Cancel), HttpStatusCode.Forbidden, "storage.permission_denied");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"inbox/files/{dropped.GetProperty("id").GetString()}", a.AccessToken, project), Cancel),
            HttpStatusCode.NotFound, "storage.file_not_found");

        // gallery: users read but never upload; the refusal comes before the body (no Content-Length check, no staged file).
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "gallery/files", a.AccessToken, project, content: Form(new byte[2 * 1024 * 1024])), Cancel),
            HttpStatusCode.Forbidden, "storage.permission_denied");
        Assert.Empty(host.Staged());
    }

    [Fact]
    public async Task Rules_tightened_while_an_upload_streams_refuse_it_at_the_locked_recheck()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var file = (await UploadAsUserAsync(client, a.AccessToken, project, "private", "a.png")).GetProperty("id").GetString()!;

        // The body is held open until the rules change; then the upload and the replace finish against the new rules.
        var upload = await SendWhileAsync(client, Files(HttpMethod.Post, "private/files", a.AccessToken, project), () =>
            client.SendAsync(Console(HttpMethod.Patch, "/private", admin, project, new { rules = new { create = L() } }), Cancel));
        await ProblemAsync(upload, HttpStatusCode.Forbidden, "storage.permission_denied");

        var replace = await SendWhileAsync(client, Files(HttpMethod.Post, $"private/files/{file}/content", a.AccessToken, project), () =>
            client.SendAsync(Console(HttpMethod.Patch, "/private", admin, project, new { rules = new { update = L() } }), Cancel));
        await ProblemAsync(replace, HttpStatusCode.Forbidden, "storage.permission_denied");

        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(host.Blobs());
        Assert.Empty(host.Staged());
    }

    [Fact]
    public async Task Limits_tightened_while_an_upload_streams_refuse_it_at_the_locked_recheck()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var file = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString()!;
        var before = await StorageOutboxAsync(owner, project);

        foreach (var path in new[] { "photos/files", $"photos/files/{file}/content" })
        {
            var size = await SendWhileAsync(client, Files(HttpMethod.Post, path, key, project), () => LimitAsync(Png.Length - 1, []));
            await ProblemAsync(size, HttpStatusCode.RequestEntityTooLarge, "storage.file_too_large");
            (await LimitAsync(1024, [])).EnsureSuccessStatusCode();

            var type = await SendWhileAsync(client, Files(HttpMethod.Post, path, key, project), () => LimitAsync(1024, ["application/pdf"]));
            await ProblemAsync(type, HttpStatusCode.UnsupportedMediaType, "storage.mime_type_not_allowed");
            (await LimitAsync(1024, [])).EnsureSuccessStatusCode();
        }

        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(host.Blobs());
        Assert.Empty(host.Staged());
        Assert.Equal(before, (await StorageOutboxAsync(owner, project)).Where(e => !e.StartsWith("bucket.updated", StringComparison.Ordinal)));

        Task<HttpResponseMessage> LimitAsync(int size, string[] types) =>
            client.SendAsync(Console(HttpMethod.Patch, "/photos", admin, project, new { max_file_size = size, allowed_mime_types = types }), Cancel);
    }

    [Fact]
    public async Task Bypass_callers_keep_full_access_whatever_the_rules()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var (_, boss) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead, ApiScopes.StorageWrite, "admin"]);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead]);
        var file = (await UploadAsUserAsync(client, a.AccessToken, project, "private", "a.png")).GetProperty("id").GetString()!;

        Assert.Equal([file], await ListIdsAsync(client, key, project, "private"));
        Assert.Equal([file], await ListIdsAsync(client, boss, project, "private"));
        await JsonAsync(await client.SendAsync(Console(HttpMethod.Get, $"/private/files/{file}", admin, project), Cancel), HttpStatusCode.OK, Cancel);

        // An agent without admin matches like a guest: the owner only bucket is closed to it.
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, "private/files", agent, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/storage/buckets/private/files/{file}/url", agent, project), Cancel),
            HttpStatusCode.NotFound, "storage.bucket_not_found");
    }

    [Fact]
    public async Task The_filtered_list_equals_the_files_can_read_allows_for_generated_rules()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var users = new List<TestUser>();
        for (var i = 0; i < 3; i++)
        {
            users.Add(await client.SignedInUserAsync(key, project, Cancel));
        }

        (await client.UpdateUserAsync(key, project, users[0].UserId, new { labels = L("staff") }, Cancel)).EnsureSuccessStatusCode();
        (await client.UpdateUserAsync(key, project, users[1].UserId, new { labels = L("vip", "staff") }, Cancel)).EnsureSuccessStatusCode();
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead]);
        var labels = new Dictionary<string, string[]> { [users[0].UserId] = ["staff"], [users[1].UserId] = ["staff", "vip"], [users[2].UserId] = [] };

        await client.CreateBucketAsync(admin, project, new { name = "mixed" });
        var files = new List<(string Id, string? Owner)>();
        foreach (var owner in new string?[] { null, users[0].UserId, users[1].UserId, users[2].UserId, users[2].UserId, null })
        {
            var made = await client.UploadAsync(key, project, Png, ownerId: owner, bucket: "mixed");
            files.Add((made.GetProperty("id").GetString()!, owner));
        }

        string[] pool = ["any", "guests", "users", "owner", $"user:{users[1].UserId}", "label:staff", "label:vip", "label:none"];
        var random = new Random(43);
        var cases = 0;
        var callers = new List<(string? Bearer, string? User)> { (null, null), (agent, null) };
        callers.AddRange(users.Select(u => ((string?)u.AccessToken, (string?)u.UserId)));
        while (cases < 500)
        {
            var read = pool.Where(_ => random.Next(3) == 0).ToArray();
            await JsonAsync(await client.SendAsync(Console(HttpMethod.Patch, "/mixed", admin, project, new { rules = new { read } }), Cancel), HttpStatusCode.OK, Cancel);
            foreach (var (bearer, user) in callers)
            {
                cases++;
                var expected = files.Where(f => read.Any(p => Matches(p, user, user is null ? [] : labels[user], f.Owner))).Select(f => f.Id).Order(StringComparer.Ordinal).ToList();
                var everRead = read.Any(p => Matches(p, user, user is null ? [] : labels[user], user) || Matches(p, user, user is null ? [] : labels[user], null)
                    || Matches(p, user, user is null ? [] : labels[user], "usr_other"));
                using var answer = await client.SendAsync(Files(HttpMethod.Get, "mixed/files?limit=200", bearer, project), Cancel);
                if (!everRead)
                {
                    Assert.NotEqual(HttpStatusCode.OK, answer.StatusCode);
                    Assert.Empty(expected);
                    continue;
                }

                var listed = (await JsonAsync(answer, HttpStatusCode.OK, Cancel)).GetProperty("data").EnumerateArray().Select(f => f.GetProperty("id").GetString()!)
                    .Order(StringComparer.Ordinal).ToList();
                Assert.True(expected.SequenceEqual(listed), $"read [{string.Join(", ", read)}] for {user ?? bearer ?? "guest"}: expected [{string.Join(", ", expected)}], listed [{string.Join(", ", listed)}]");
            }
        }
    }

    private static string[] L(params string[] items) => items;

    private static bool Matches(string principal, string? user, string[] labels, string? owner) => principal switch
    {
        "any" => true,
        "guests" => user is null,
        "users" => user is not null,
        "owner" => user is not null && owner == user,
        _ when principal.StartsWith("user:", StringComparison.Ordinal) => principal[5..] == user,
        _ when principal.StartsWith("label:", StringComparison.Ordinal) => user is not null && labels.Contains(principal[6..]),
        _ => false,
    };

    /// <summary>Sends an upload whose body stops after its first bytes, runs <paramref name="meanwhile"/>, then lets the body finish.</summary>
    private static async Task<HttpResponseMessage> SendWhileAsync(HttpClient client, HttpRequestMessage request, Func<Task<HttpResponseMessage>> meanwhile)
    {
        var gate = new TaskCompletionSource();
        var body = new GatedContent(Form(Png), gate.Task);
        request.Content = body;
        var sending = client.SendAsync(request, Cancel);
        await body.Started.WaitAsync(Cancel);
        (await meanwhile()).EnsureSuccessStatusCode();
        gate.SetResult();
        return await sending;
    }

    internal static async Task<JsonElement> UploadAsUserAsync(HttpClient client, string? token, string project, string bucket, string name, string? ownerId = null) =>
        await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, $"{bucket}/files", token, project, content: Form(Png, name, ownerId: ownerId)), Cancel), HttpStatusCode.Created, Cancel);

    internal static async Task<List<string>> ListIdsAsync(HttpClient client, string? bearer, string project, string bucket) =>
        [.. (await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"{bucket}/files", bearer, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").EnumerateArray().Select(f => f.GetProperty("id").GetString()!)];

    /// <summary>A body that sends its first bytes, then waits for a gate before the rest, so a test can act mid upload. Its length is known up front.</summary>
    private sealed class GatedContent : HttpContent
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly byte[] _bytes;
        private readonly Task _gate;

        public GatedContent(HttpContent inner, Task gate)
        {
            _bytes = inner.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            _gate = gate;
            foreach (var header in inner.Headers.Where(h => h.Key != "Content-Length"))
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            inner.Dispose();
        }

        public Task Started => _started.Task;

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(_bytes.AsMemory(0, 16));
            await stream.FlushAsync();
            _started.SetResult();
            await _gate;
            await stream.WriteAsync(_bytes.AsMemory(16));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }
    }
}
