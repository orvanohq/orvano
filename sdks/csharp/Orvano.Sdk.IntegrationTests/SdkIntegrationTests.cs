using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Orvano.Types;
using JsonObject = System.Text.Json.Nodes.JsonObject;

namespace Orvano.Sdk.IntegrationTests;

/// <summary>
/// The C# SDK against a real Orvano (spec 0073, AC-13): <c>tools/Orvano.SdkTestServer</c> writes
/// <c>.sdk-test-server.json</c>. Without the file these tests skip, unless <c>ORVANO_TEST_SERVER</c> names it, as CI
/// does, and then a missing file fails.
/// </summary>
public sealed class SdkIntegrationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Unique => Guid.NewGuid().ToString("N")[..10];

    [Fact]
    public async Task The_server_key_creates_reads_lists_updates_and_deletes_a_user()
    {
        using var orvano = Connect(TestServer.Read());
        var email = $"cs-{Unique}@example.com";

        var made = await orvano.User.CreateAsync(new CreateUserRequest { Email = email, Labels = ["cs"] }, cancellationToken: Token);
        try
        {
            Assert.StartsWith("usr_", made.Id, StringComparison.Ordinal);
            Assert.Equal(email, (await orvano.User.GetAsync(made.Id, Token)).Email);

            var found = new List<string>();
            await foreach (var user in orvano.User.ListAllAsync(search: email, limit: 1, cancellationToken: Token))
            {
                found.Add(user.Id);
            }

            Assert.Equal([made.Id], found);

            var blocked = await orvano.User.UpdateAsync(made.Id, new UpdateUserRequest { Blocked = true }, cancellationToken: Token);
            Assert.True(blocked.Blocked);
        }
        finally
        {
            await orvano.User.DeleteAsync(made.Id, cancellationToken: Token);
        }

        var gone = await Assert.ThrowsAsync<OrvanoApiException>(() => orvano.User.GetAsync(made.Id, Token));
        Assert.Equal(404, gone.Status);
    }

    [Fact]
    public async Task A_dry_run_answers_the_effects_and_changes_nothing()
    {
        using var orvano = Connect(TestServer.Read());
        var email = $"cs-dry-{Unique}@example.com";

        var dry = await orvano.User.DryRun.CreateAsync(new CreateUserRequest { Email = email }, Token);

        Assert.True(dry.DryRun);
        Assert.Equal(201, dry.Status);
        Assert.Equal(email, dry.Result!.Email);
        Assert.Empty(await orvano.User.ListAsync(search: email, cancellationToken: Token) is { } page ? page.Data : []);
    }

    [Fact]
    public async Task Rows_round_trip_through_From_and_Table()
    {
        using var orvano = Connect(TestServer.Read());
        var title = $"cs-{Unique}";

        var id = await orvano.Db.From("notes").InsertIdAsync(new JsonObject { ["title"] = title }, cancellationToken: Token);
        try
        {
            var raw = Assert.Single((await orvano.Db.From("notes").Eq("title", title).PageAsync(Token)).Data);
            Assert.Equal(id, raw["id"]!.GetValue<string>());
            Assert.False(raw["done"]!.GetValue<bool>());

            var notes = orvano.Db.Table(Tables.Notes);
            var updated = await notes.UpdateAsync(id, new NoteUpdate { Done = true }, cancellationToken: Token);
            Assert.True(updated.Done);
            Assert.Equal(title, updated.Title);

            var typed = Assert.Single((await notes.Where(Tables.Notes.Title.Eq(title)).Where(Tables.Notes.Done.Eq(true)).PageAsync(Token)).Data);
            Assert.Equal(updated, typed);
            Assert.Equal(1, await notes.Where(Tables.Notes.Title.Eq(title)).CountAsync(Token));
            Assert.Equal(title, (await notes.FindAsync(id, Token))!.Title);

            var second = await notes.InsertAsync(new NoteInsert { Title = title + "-2" }, cancellationToken: Token);
            Assert.False(second.Done);
            await notes.DeleteAsync(second.Id, cancellationToken: Token);
            Assert.Null(await notes.FindAsync(second.Id, Token));
        }
        finally
        {
            await orvano.Db.From("notes").DeleteAsync(id, cancellationToken: Token);
        }
    }

    // Spec 0094, AC-25: Db.Database picks another database, whose rows stay apart from default's.
    [Fact]
    public async Task Rows_of_another_database_stay_apart()
    {
        using var orvano = Connect(TestServer.Read());
        var title = $"cs-analytics-{Unique}";
        var analytics = orvano.Db.Database("analytics").Table(Tables.Notes);

        var id = await orvano.Db.Database("analytics").From("notes").InsertIdAsync(new JsonObject { ["title"] = title }, cancellationToken: Token);
        try
        {
            Assert.Equal(title, (await analytics.FindAsync(id, Token))?.Title);
            Assert.Empty((await orvano.Db.From("notes").Eq("title", title).PageAsync(Token)).Data);
            var missing = await Assert.ThrowsAsync<OrvanoApiException>(() => orvano.Db.Database("nowhere").From("notes").CountAsync(Token));
            Assert.Equal("db.database_not_found", missing.Code);
        }
        finally
        {
            await analytics.DeleteAsync(id, cancellationToken: Token);
        }
    }

    [Fact]
    public async Task A_file_uploads_downloads_byte_equal_and_deletes()
    {
        var server = TestServer.Read();
        using var orvano = Connect(server);
        byte[] bytes = [9, 8, 7, 0, 255];

        var stored = await orvano.File.UploadAsync(server.Bucket, new UploadFileForm
        {
            File = OrvanoUpload.FromBytes(bytes, $"cs-{Unique}.bin"),
            Metadata = new JsonObject { ["from"] = "cs" },
        }, cancellationToken: Token);

        Assert.Equal(bytes.Length, stored.Size);
        Assert.Equal(bytes, await orvano.File.DownloadAsync(server.Bucket, stored.Id, cancellationToken: Token));

        await orvano.File.DeleteAsync(server.Bucket, stored.Id, cancellationToken: Token);
        var gone = await Assert.ThrowsAsync<OrvanoApiException>(() => orvano.File.DownloadAsync(server.Bucket, stored.Id, cancellationToken: Token));
        Assert.Equal("storage.file_not_found", gone.Code);
    }

    // A stream that cannot seek, with its length and without, and a name that needs filename*.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stream_of_known_or_unknown_length_uploads_under_its_own_name(bool known)
    {
        var server = TestServer.Read();
        using var orvano = Connect(server);
        byte[] bytes = [9, 8, 7, 0, 255];
        var name = $"cs \"{Unique}\" é.bin";
        await using var stream = new System.IO.Compression.DeflateStream(new MemoryStream(Deflate(bytes)), System.IO.Compression.CompressionMode.Decompress);

        var stored = await orvano.File.UploadAsync(server.Bucket, new UploadFileForm
        {
            File = OrvanoUpload.FromStream(stream, name, length: known ? bytes.Length : null),
        }, cancellationToken: Token);
        try
        {
            Assert.Equal(name, stored.Name);
            Assert.Equal(bytes, await orvano.File.DownloadAsync(server.Bucket, stored.Id, cancellationToken: Token));
            Assert.True(stream.CanRead);
        }
        finally
        {
            await orvano.File.DeleteAsync(server.Bucket, stored.Id, cancellationToken: Token);
        }
    }

    private static byte[] Deflate(byte[] bytes)
    {
        using var packed = new MemoryStream();
        using (var deflate = new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionMode.Compress))
        {
            deflate.Write(bytes);
        }

        return packed.ToArray();
    }

    [Fact]
    public async Task A_template_is_created_read_and_deleted()
    {
        using var orvano = Connect(TestServer.Read());
        var key = $"cs_{Unique}";

        var made = await orvano.Template.CreateAsync(new CreateTemplateRequest
        {
            Key = key,
            Name = "C# test",
            Subject = "Hello {{name}}",
            Text = "Hi {{name}}",
        }, cancellationToken: Token);

        Assert.Equal(key, made.Key);
        Assert.Equal("Hello {{name}}", (await orvano.Template.GetAsync(key, Token)).Subject);
        await orvano.Template.DeleteAsync(key, cancellationToken: Token);
        await Assert.ThrowsAsync<OrvanoApiException>(() => orvano.Template.GetAsync(key, Token));
    }

    [Fact]
    public async Task A_refused_call_throws_with_its_code_and_request_id()
    {
        var server = TestServer.Read();
        using var orvano = new OrvanoServer(new OrvanoServerOptions
        {
            Url = server.Url,
            Project = server.Project,
            ApiKey = "ork_" + new string('a', 48),
        });

        var refused = await Assert.ThrowsAsync<OrvanoApiException>(() => orvano.User.ListAsync(cancellationToken: Token));

        Assert.Equal(401, refused.Status);
        Assert.Equal(OrvanoErrorCodes.ApiKeyInvalid, refused.Code);
        Assert.False(string.IsNullOrEmpty(refused.RequestId));
        Assert.DoesNotContain("ork_", refused.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_committed_types_equal_what_the_server_answers_for_notes()
    {
        var server = TestServer.Read();
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(server.Url, "/v1/db/default/types?lang=cs"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.CliToken);
        request.Headers.Add("Orvano-Project", server.Project);
        using var response = await http.SendAsync(request, Token);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.True(response.IsSuccessStatusCode, body);

        var answered = JsonNode.Parse(body)!["content"]!.GetValue<string>();
        Assert.Equal(CommittedTypes.NotesParts(CommittedTypes.Read()), CommittedTypes.NotesParts(answered));
    }

    private static OrvanoServer Connect(TestServer server) => new(new OrvanoServerOptions
    {
        Url = server.Url,
        Project = server.Project,
        ApiKey = server.ServerKey,
    });
}

/// <summary>The committed <c>Integration/OrvanoTypes.cs</c>: these checks need no server, so they always run.</summary>
public sealed class CommittedTypesTests
{
    [Fact]
    public void The_committed_types_hold_the_notes_table()
    {
        var text = CommittedTypes.Read();

        Assert.StartsWith("// Generated by `orvano types --lang cs` (format 1) from schema version ", text, StringComparison.Ordinal);
        Assert.Equal(3, CommittedTypes.NotesParts(text).Length);
        Assert.Equal("notes", Tables.Notes.Name);
        Assert.Equal("title", Tables.Notes.Title.Name);
        Assert.True(Tables.Notes.Title.Required);
    }

    [Fact]
    public void The_committed_note_reads_and_writes_its_row()
    {
        var note = Note.FromJson(new JsonObject
        {
            ["id"] = "row_1",
            ["created_at"] = "2026-01-01T00:00:00.000000Z",
            ["updated_at"] = "2026-01-01T00:00:00.000000Z",
            ["owner_id"] = null,
            ["title"] = "a",
            ["done"] = false,
        });

        Assert.Equal("a", note.Title);
        Assert.Equal("""{"title":"b"}""", new NoteInsert { Title = "b" }.ToJson().ToJsonString());
        Assert.Equal("""{"done":true}""", new NoteUpdate { Done = true }.ToJson().ToJsonString());
    }
}

/// <summary>Reads the committed types file and cuts out the parts that belong to <c>notes</c>.</summary>
internal static class CommittedTypes
{
    public static string Read() => File.ReadAllText(Path.Combine(TestServer.RepoRoot(), "sdks/csharp/Orvano.Sdk.IntegrationTests/Integration/OrvanoTypes.cs"));

    /// <summary>The <c>Tables.Notes</c> member, and the notes row through its table class.</summary>
    public static string[] NotesParts(string text)
    {
        var lines = text.Split('\n');
        var member = Array.Find(lines, l => l.Contains("global::Orvano.Types.NotesTable Notes { get; }", StringComparison.Ordinal));
        var start = text.IndexOf("/// <summary>A row of <c>notes</c>.</summary>\n", StringComparison.Ordinal);
        var table = text.IndexOf("\npublic sealed class NotesTable ", StringComparison.Ordinal);
        var end = table < 0 ? -1 : text.IndexOf("\n}\n", table, StringComparison.Ordinal);
        Assert.True(member is not null && start >= 0 && end >= 0, "The types file has no notes table.");
        return [member!, text[start..(end + 3)], text.Split('\n', 2)[0].Split(" from schema version ")[0]];
    }
}

/// <summary>The SDK test server's file (<c>tools/Orvano.SdkTestServer</c>).</summary>
internal sealed record TestServer(Uri Url, string Project, string ServerKey, string Bucket, string CliToken)
{
    public static TestServer Read()
    {
        var named = Environment.GetEnvironmentVariable("ORVANO_TEST_SERVER");
        var path = named is { Length: > 0 } ? named : Path.Combine(RepoRoot(), ".sdk-test-server.json");
        if (!File.Exists(path))
        {
            if (named is { Length: > 0 })
            {
                Assert.Fail($"ORVANO_TEST_SERVER names {path}, which does not exist. Start tools/Orvano.SdkTestServer first.");
            }

            Assert.Skip("No .sdk-test-server.json. Start tools/Orvano.SdkTestServer to run the C# SDK integration suite.");
        }

        var json = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))!;
        string Text(string name) => json[name]?.GetValue<string>()
            ?? throw new InvalidOperationException($"The test server file has no {name}. Restart tools/Orvano.SdkTestServer.");
        return new TestServer(new Uri(Text("url")), Text("project"), Text("server_key"), Text("bucket"), Text("cli_token"));
    }

    public static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Orvano.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repo root above the test folder.");
        }

        return root;
    }

    // The key and token never print with the record.
    public override string ToString() => $"TestServer({Url}, {Project})";
}
