using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0041, AC-7 and AC-10, at the byte level: hand written multipart bodies that reach each of the reader's limits,
/// and paths hidden in the file part's own file name (plain and RFC 5987). Each refusal leaves nothing on disk.
/// </summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class StorageMultipartTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private const string Boundary = "b0undary";

    /// <summary>One part: its header lines (without the CRLF) and its body.</summary>
    private sealed record Part(string[] Headers, byte[] Body);

    private static Part FilePart(string disposition = "form-data; name=\"file\"; filename=\"cat.png\"") =>
        new([$"Content-Disposition: {disposition}", "Content-Type: image/png"], Png);

    private static Part TextPart(string name, string value) => new([$"Content-Disposition: form-data; name=\"{name}\""], Encoding.UTF8.GetBytes(value));

    private static ByteArrayContent Raw(string boundary, params Part[] parts)
    {
        using var body = new MemoryStream();
        foreach (var part in parts)
        {
            body.Write(Encoding.ASCII.GetBytes($"--{boundary}\r\n"));
            foreach (var header in part.Headers)
            {
                body.Write(Encoding.UTF8.GetBytes(header + "\r\n"));
            }

            body.Write("\r\n"u8);
            body.Write(part.Body);
            body.Write("\r\n"u8);
        }

        body.Write(Encoding.ASCII.GetBytes($"--{boundary}--\r\n"));
        var content = new ByteArrayContent(body.ToArray());
        content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
        return content;
    }

    private async Task<(OrvanoAppFactory Host, HttpClient Client, string Owner, string Project, string Key)> StartAsync()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        return (host, client, owner, project, key);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        return document.RootElement.Clone();
    }

    private static async Task<string> ProblemCodeAsync(HttpClient client, string key, string project, HttpContent content)
    {
        using var response = await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: content), Cancel);
        Assert.False(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Cancel));
        return $"{(int)response.StatusCode} {(await ReadJsonAsync(response)).GetProperty("code").GetString()}";
    }

    // covers: AC-7
    [Fact]
    public async Task A_well_formed_hand_written_body_is_accepted_with_its_parts_in_any_order()
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        using var response = await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project,
            content: Raw(Boundary, TextPart("metadata", """{"k":"v"}"""), FilePart(), TextPart("name", "pets/cat.png"))), Cancel);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var file = await ReadJsonAsync(response);
        Assert.Equal("pets/cat.png", file.GetProperty("name").GetString());
        Assert.Equal("v", file.GetProperty("metadata").GetProperty("k").GetString());
        Assert.Equal(Sha256(Png), file.GetProperty("sha256").GetString());
    }

    // covers: AC-7
    [Fact]
    public async Task Each_reader_limit_answers_upload_invalid_and_leaves_nothing()
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        var cases = new (string Why, HttpContent Content)[]
        {
            ("a boundary of 71 characters", Raw(new string('b', 71), FilePart())),
            ("five parts", Raw(Boundary, FilePart(), TextPart("name", "a"), TextPart("metadata", "{}"), TextPart("owner_id", "usr_01jdzx1qxq5z9w3f8w2v0m7k6c"), TextPart("name", "b"))),
            ("over 32 KiB of text parts", Raw(Boundary, FilePart(), TextPart("name", new string('a', 32 * 1024 + 1)))),
            ("a text part that is not UTF-8", Raw(Boundary, FilePart(), new Part(["Content-Disposition: form-data; name=\"name\""], [0xC3, 0x28]))),
            ("seventeen headers in one part", Raw(Boundary, new Part([.. FilePart().Headers, .. Enumerable.Range(0, 15).Select(i => $"X-Extra-{i}: x")], Png))),
            ("over 16 KiB of headers in one part", Raw(Boundary, new Part([.. FilePart().Headers, "X-Big: " + new string('x', 16 * 1024)], Png))),
            ("a part with no name", Raw(Boundary, new Part(["Content-Disposition: form-data; filename=\"cat.png\"", "Content-Type: image/png"], Png))),
            ("a part with no Content-Disposition", Raw(Boundary, new Part(["Content-Type: image/png"], Png))),
            ("a body cut before its closing boundary", Truncated()),
        };

        foreach (var (why, content) in cases)
        {
            Assert.Equal($"{why}: 400 storage.upload_invalid", $"{why}: {await ProblemCodeAsync(client, key, project, content)}");
        }

        Assert.Empty(host.Blobs());
        Assert.Empty(host.Staged());

        static ByteArrayContent Truncated()
        {
            var whole = Raw(Boundary, FilePart()).ReadAsByteArrayAsync().GetAwaiter().GetResult();
            var cut = new ByteArrayContent(whole[..^20]);
            cut.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={Boundary}");
            return cut;
        }
    }

    // covers: AC-10
    [Theory]
    [InlineData("form-data; name=\"file\"; filename=\"../../etc/passwd\"")]
    [InlineData("form-data; name=\"file\"; filename=\"..\\\\..\\\\boot.ini\"")]
    [InlineData("form-data; name=\"file\"; filename=\"/etc/passwd\"")]
    [InlineData("form-data; name=\"file\"; filename*=UTF-8''..%2F..%2Fetc%2Fpasswd")]
    [InlineData("form-data; name=\"file\"; filename=\"safe.png\"; filename*=UTF-8''a%2F..%2F..%2Fb")]
    [InlineData("form-data; name=\"file\"; filename*=UTF-8''a%00b")]
    public async Task A_path_in_the_file_parts_own_name_is_refused_and_writes_nothing(string disposition)
    {
        var (host, client, owner, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        Assert.Equal("400 request.validation_failed", await ProblemCodeAsync(client, key, project, Raw(Boundary, FilePart(disposition))));
        Assert.Empty(host.Blobs());
        Assert.Empty(host.Staged());
        Assert.Equal(["bucket.created -"], await StorageOutboxAsync(owner, project));
    }

    // covers: AC-7, AC-10
    [Fact]
    public async Task The_rfc_5987_file_name_wins_and_a_name_part_wins_over_both()
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        async Task<string?> NameOfAsync(HttpContent content)
        {
            using var response = await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: content), Cancel);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadJsonAsync(response)).GetProperty("name").GetString();
        }

        Assert.Equal("résumé.png", await NameOfAsync(Raw(Boundary, FilePart("form-data; name=\"file\"; filename=\"resume.png\"; filename*=UTF-8''r%C3%A9sum%C3%A9.png"))));
        Assert.Equal("chosen.png", await NameOfAsync(Raw(Boundary, FilePart("form-data; name=\"file\"; filename=\"../../evil.png\""), TextPart("name", "chosen.png"))));

        // A name part that is itself a path is refused even when the file name is fine.
        Assert.Equal("400 request.validation_failed", await ProblemCodeAsync(client, key, project, Raw(Boundary, FilePart(), TextPart("name", "../x"))));
    }

    // covers: AC-11
    [Fact]
    public async Task A_name_with_header_breaking_characters_is_refused_before_it_can_reach_a_header()
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        foreach (var name in new[] { "a\r\nSet-Cookie: x=1", "a\nb", "a\u0085b", "a\u0007b" })
        {
            Assert.Equal("400 request.validation_failed", await ProblemCodeAsync(client, key, project, Raw(Boundary, FilePart(), TextPart("name", name))));
        }

        // A name full of quotes, semicolons and percent signs is stored, and its header stays one well formed value.
        var id = (await client.UploadAsync(key, project, Png, name: "x\";a=b;%0d%0a.png")).GetProperty("id").GetString();
        using var download = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", key, project), Cancel);
        var disposition = download.Content.Headers.NonValidated["Content-Disposition"].ToString();
        Assert.Equal("attachment; filename=\"x__a=b__0d_0a.png\"; filename*=UTF-8''x%22%3Ba%3Db%3B%250d%250a.png", disposition);
        Assert.True(ContentDispositionHeaderValue.TryParse(disposition, out var parsed));
        Assert.Equal("attachment", parsed.DispositionType);
    }
}
