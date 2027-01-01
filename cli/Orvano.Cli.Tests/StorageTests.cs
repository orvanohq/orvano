using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Orvano.Cli.Commands.Storage;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano storage ls|cp|rm|sign</c> (spec 0070, AC-15 to AC-19).</summary>
public sealed class StorageTests : IDisposable
{
    private const string FileId = "fil_01jf0000000000000000000000";
    private const string OtherId = "fil_01jf0000000000000000000001";
    private const string Files = "/v1/storage/buckets/avatars/files";

    private readonly TestCli _cli = new();

    public StorageTests()
    {
        _cli.SignIn();
        _cli.Link();
    }

    public void Dispose() => _cli.Dispose();

    private static string Stored(string name, string id = FileId, long size = 5) => $$"""
        {"id":"{{id}}","bucket":"avatars","bucket_id":"bkt_01jf0000000000000000000000","name":"{{name}}","size":{{size}},"mime_type":"image/png","sha256":"00",
         "owner_id":null,"metadata":{},"created_at":"2026-12-08T12:00:00Z","updated_at":"2026-12-08T12:00:00Z"}
        """;

    private static string Page(params string[] items) => $$"""{"data":[{{string.Join(",", items)}}],"next_cursor":null}""";

    private string Local(string name, string content = "hello")
    {
        var path = Path.Combine(_cli.Work, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // ---- AC-15: remote paths ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("avatars:me.png", "avatars", "me.png")]
    [InlineData("avatars:", "avatars", "")]
    [InlineData("avatars:2026/a:b.png", "avatars", "2026/a:b.png")]
    [InlineData("my-bucket_2:x", "my-bucket_2", "x")]
    public void A_bucket_before_a_colon_is_remote(string argument, string bucket, string path)
    {
        var remote = RemotePath.Parse(argument);
        Assert.NotNull(remote);
        Assert.Equal(bucket, remote.Bucket);
        Assert.Equal(path, remote.Path);
    }

    [Theory]
    [InlineData("./avatars:me.png")]
    [InlineData("/tmp/avatars:me.png")]
    [InlineData("~/a:b")]
    [InlineData("C:\\files\\me.png")]
    [InlineData("C:/files/me.png")]
    [InlineData("-")]
    [InlineData("me.png")]
    [InlineData("Avatars:me.png")]
    [InlineData("buckets:me.png")]
    [InlineData(":me.png")]
    public void Anything_else_is_local(string argument) => Assert.Null(RemotePath.Parse(argument));

    [Fact]
    public void A_file_id_is_recognized_and_a_name_is_normalized()
    {
        Assert.True(RemotePath.Parse($"avatars:{FileId}")!.IsFileId);
        Assert.False(RemotePath.Parse("avatars:fil_short")!.IsFileId);
        Assert.Equal("caf\u00e9.png", RemotePath.Parse("avatars:cafe\u0301.png")!.Path);
    }

    [Theory]
    [InlineData("2026/me.png", "me.png")]
    [InlineData("notes.txt", "notes.txt")]
    public void A_safe_stored_name_becomes_the_local_name(string stored, string local) => Assert.Equal(local, StorageCommands.LocalName(stored));

    [Theory]
    [InlineData("2026/")]
    [InlineData("..")]
    [InlineData("a/..")]
    [InlineData("a\\b.png")]
    [InlineData("c:evil")]
    [InlineData("bad\u0001name")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("com1.log")]
    public void An_unsafe_stored_name_is_refused(string stored) =>
        Assert.Equal("cli.input_invalid", Assert.Throws<Core.CliException>(() => StorageCommands.LocalName(stored)).Code);

    // ---- AC-16: ls ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Ls_lists_the_buckets()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets?limit=200", 200, Page("""
            {"id":"bkt_1","name":"avatars","public":false,"max_file_size":1048576,"allowed_mime_types":["image/png"]}
            """, """{"id":"bkt_2","name":"docs","public":true,"max_file_size":5242880,"allowed_mime_types":[]}"""));

        Assert.Equal(0, await _cli.RunAsync("storage", "ls"));
        var lines = _cli.Out.TrimEnd().Split('\n');
        Assert.Equal("NAME\tPUBLIC\tMAX FILE SIZE\tALLOWED TYPES", lines[0]);
        Assert.Equal("avatars\tno\t1 MiB\timage/png", lines[1]);
        Assert.Equal("docs\tyes\t5 MiB\tany", lines[2]);
    }

    [Fact]
    public async Task Ls_browses_one_level_of_a_bucket()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets/avatars/browse?prefix=2026%2F&limit=100", 200, """
            {"data":[{"kind":"folder","name":"12","path":"2026/12/","file":null,"thumbnail_url":null,"thumbnail_expires_at":null},
                     {"kind":"file","name":"me.png","path":"2026/me.png","file":{{FILE}},"thumbnail_url":null,"thumbnail_expires_at":null}],
             "next_cursor":"c1"}
            """.Replace("{{FILE}}", Stored("2026/me.png"), StringComparison.Ordinal));

        Assert.Equal(0, await _cli.RunAsync("storage", "ls", "avatars:2026"));
        var lines = _cli.Out.TrimEnd().Split('\n');
        Assert.Equal("KIND\tNAME\tSIZE\tID\tUPDATED", lines[0]);
        Assert.StartsWith("folder\t12/\t", lines[1], StringComparison.Ordinal);
        Assert.Equal($"file\tme.png\t5 B\t{FileId}\t2026-12-08T12:00:00Z", lines[2]);
        Assert.Contains("--cursor c1", _cli.Error, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("storage", "ls", "avatars:2026/", "--json"));
        Assert.Equal("avatars", _cli.OutJson["bucket"]!.GetValue<string>());
        Assert.Equal("2026/", _cli.OutJson["prefix"]!.GetValue<string>());
        Assert.Equal("c1", _cli.OutJson["next_cursor"]!.GetValue<string>());
        Assert.Equal(2, _cli.OutJson["data"]!.AsArray().Count);
    }

    [Fact]
    public async Task Ls_refuses_a_local_path()
    {
        Assert.Equal(2, await _cli.RunAsync("storage", "ls", "avatars"));
        Assert.Empty(_cli.Api.Requests);
    }

    // ---- AC-17: upload ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Cp_uploads_one_file_with_its_type_name_and_metadata()
    {
        Local("me.png");
        _cli.Api.On(HttpMethod.Post, Files, 201, Stored("profile/me.png"));

        Assert.Equal(0, await _cli.RunAsync("storage", "cp", "me.png", "avatars:profile/", "--metadata", """{"alt":"Me"}"""));
        var sent = _cli.Api.Requests[^1];
        Assert.StartsWith("multipart/form-data", sent.Header("Content-Type"), StringComparison.Ordinal);
        Assert.Contains("Content-Type: image/png", sent.Body, StringComparison.Ordinal);
        Assert.Contains("name=file; filename=me.png", sent.Body, StringComparison.Ordinal);
        Assert.Contains("profile/me.png", sent.Body, StringComparison.Ordinal);
        Assert.Contains("""{"alt":"Me"}""", sent.Body, StringComparison.Ordinal);
        Assert.NotNull(sent.Header("Idempotency-Key"));
        Assert.Equal($"Uploaded profile/me.png (5 B) as {FileId}.", _cli.Out.Trim());
    }

    [Fact]
    public async Task Cp_names_the_file_by_the_target_path()
    {
        Local("me.png");
        _cli.Api.On(HttpMethod.Post, Files, 201, Stored("avatar.png"));
        Assert.Equal(0, await _cli.RunAsync("storage", "cp", "me.png", "avatars:avatar.png", "--json"));
        Assert.Contains("avatar.png", _cli.Api.Requests[^1].Body, StringComparison.Ordinal);
        Assert.Equal(FileId, _cli.OutJson["files"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cp_replaces_a_file_named_by_id()
    {
        Local("me.png");
        _cli.Api.On(HttpMethod.Post, $"{Files}/{FileId}/content", 200, Stored("me.png"));
        Assert.Equal(0, await _cli.RunAsync("storage", "cp", "me.png", $"avatars:{FileId}"));
        Assert.Single(_cli.Api.Requests);
    }

    [Fact]
    public async Task Cp_recursive_uploads_every_file_in_order_and_says_where_it_stopped()
    {
        Local(Path.Combine("site", "b.txt"));
        Local(Path.Combine("site", "a", "c.txt"));
        Local(Path.Combine("site", "d.txt"));
        _cli.Api.On(HttpMethod.Post, Files, _ => Json(201, Stored("www/a/c.txt")), _ => Json(201, Stored("www/b.txt", OtherId)),
            _ => Problem(413, "storage.file_too_large"));

        Assert.Equal(1, await _cli.RunAsync("storage", "cp", "site", "avatars:www", "-r"));
        var bodies = _cli.Api.To(HttpMethod.Post, Files).Select(r => r.Body!).ToList();
        Assert.Equal(3, bodies.Count);
        Assert.Contains("www/a/c.txt", bodies[0], StringComparison.Ordinal);
        Assert.Contains("www/b.txt", bodies[1], StringComparison.Ordinal);
        Assert.Contains("www/d.txt", bodies[2], StringComparison.Ordinal);
        Assert.Contains("Stopped after 2 of 3 files. Already uploaded: www/a/c.txt, www/b.txt.", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cp_refuses_bad_inputs_before_any_call()
    {
        Local("me.png");
        Directory.CreateDirectory(Path.Combine(_cli.Work, "site"));
        Assert.Equal(2, await _cli.RunAsync("storage", "cp", "me.png", "other.png"));
        Assert.Equal(2, await _cli.RunAsync("storage", "cp", "avatars:a", "avatars:b"));
        Assert.Equal(2, await _cli.RunAsync("storage", "cp", "site", "avatars:"));
        Assert.Equal(2, await _cli.RunAsync("storage", "cp", "me.png", "avatars:", "--metadata", "[1]"));
        Assert.Equal(6, await _cli.RunAsync("storage", "cp", "missing.png", "avatars:"));
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Cp_refuses_metadata_for_a_replace_and_sends_nothing()
    {
        Local("me.png");

        Assert.Equal(2, await _cli.RunAsync("storage", "cp", "me.png", $"avatars:{FileId}", "--metadata", """{"a":1}""", "--json"));

        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("--metadata", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Cp_dry_run_stores_nothing()
    {
        Local("me.png");
        _cli.Api.On(HttpMethod.Post, Files, 200, $$"""{"dry_run":true,"status":201,"result":{{Stored("me.png")}}}""");
        Assert.Equal(0, await _cli.RunAsync("storage", "cp", "me.png", "avatars:", "--dry-run"));
        Assert.Equal("true", _cli.Api.Requests[^1].Header("Orvano-Dry-Run"));
        Assert.Equal("Dry run: would upload me.png (5 B). Nothing was stored.", _cli.Out.Trim());
    }

    [Fact]
    public async Task A_large_file_goes_over_tus_and_resumes_after_a_break()
    {
        var big = Path.Combine(_cli.Work, "video.mp4");
        var bytes = new byte[TusUpload.Threshold + 1];
        bytes[0] = 7;
        File.WriteAllBytes(big, bytes);
        const string Uploads = "/v1/storage/buckets/avatars/uploads";
        const string Upload = Uploads + "/upl_01jf0000000000000000000000";
        _cli.Api.On(HttpMethod.Post, Uploads, _ => Empty(201, ("Location", Upload), ("Tus-Resumable", "1.0.0"), ("Upload-Offset", "0")));
        _cli.Api.On(HttpMethod.Patch, Upload,
            _ => Empty(204, ("Upload-Offset", TusUpload.ChunkSize.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            Broken,
            _ => Empty(204, ("Upload-Offset", bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("Orvano-File-Id", FileId)));
        _cli.Api.On(HttpMethod.Head, Upload, _ => Empty(200, ("Upload-Offset", TusUpload.ChunkSize.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        _cli.Api.On(HttpMethod.Get, Upload, 200, $$"""{"id":"upl_01jf0000000000000000000000","file":{{Stored("video.mp4", size: bytes.Length)}}}""");

        Assert.Equal(0, await _cli.RunAsync("storage", "cp", "video.mp4", "avatars:"));
        var create = _cli.Api.To(HttpMethod.Post, Uploads).Single();
        Assert.Equal("1.0.0", create.Header("Tus-Resumable"));
        Assert.Equal(bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), create.Header("Upload-Length"));
        Assert.Equal($"name {Convert.ToBase64String(Encoding.UTF8.GetBytes("video.mp4"))},filetype {Convert.ToBase64String(Encoding.UTF8.GetBytes("video/mp4"))}",
            create.Header("Upload-Metadata"));
        var patches = _cli.Api.To(HttpMethod.Patch, Upload);
        Assert.Equal(["0", TusUpload.ChunkSize.ToString(System.Globalization.CultureInfo.InvariantCulture), TusUpload.ChunkSize.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            patches.Select(p => p.Header("Upload-Offset")));
        Assert.All(patches, p => Assert.Equal("application/offset+octet-stream", p.Header("Content-Type")));
        Assert.All(patches, p => Assert.Null(p.Header("Idempotency-Key")));
        Assert.Equal([TimeSpan.FromSeconds(1)], _cli.Waits);
        Assert.Contains("interrupted at 8388608 of", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"Uploaded video.mp4 (10 MiB) as {FileId}.", _cli.Out, StringComparison.Ordinal);
    }

    private const string Uploads = "/v1/storage/buckets/avatars/uploads";
    private const string Upload = Uploads + "/upl_01jf0000000000000000000000";

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A sparse local file of this size, and the create that starts its upload.</summary>
    private string Large(long size)
    {
        var path = Path.Combine(_cli.Work, "video.mp4");
        using (var file = File.Create(path))
        {
            file.SetLength(size);
        }

        _cli.Api.On(HttpMethod.Post, Uploads, _ => Empty(201, ("Location", Upload), ("Tus-Resumable", "1.0.0"), ("Upload-Offset", "0")));
        return path;
    }

    [Fact]
    public async Task An_upload_that_moves_on_has_five_tries_for_every_chunk()
    {
        const long Size = 6L * TusUpload.ChunkSize;
        Large(Size);
        long stored = 0;
        _cli.Api.On(HttpMethod.Patch, Upload, sent =>
        {
            // The chunk arrives each time and its answer never does.
            stored = long.Parse(sent.Header("Upload-Offset")!, CultureInfo.InvariantCulture) + TusUpload.ChunkSize;
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "ended");
        });
        _cli.Api.On(HttpMethod.Head, Upload, _ => Empty(200, ("Upload-Offset", Number(stored))));
        _cli.Api.On(HttpMethod.Get, Upload, 200, $$"""{"id":"upl_01jf0000000000000000000000","file":{{Stored("video.mp4", size: Size)}}}""");

        Assert.Equal(0, await _cli.RunAsync("storage", "cp", "video.mp4", "avatars:"));

        Assert.Equal(6, _cli.Api.To(HttpMethod.Patch, Upload).Count);
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(1), 6), _cli.Waits);
    }

    [Fact]
    public async Task An_upload_that_never_moves_on_gives_up_and_does_not_speak_of_the_login()
    {
        Large(TusUpload.Threshold + 1);
        _cli.Api.On(HttpMethod.Patch, Upload, Broken);
        _cli.Api.On(HttpMethod.Head, Upload, _ => Empty(200, ("Upload-Offset", "0")));

        Assert.Equal(9, await _cli.RunAsync("storage", "cp", "video.mp4", "avatars:", "--json"));

        Assert.Equal(5, _cli.Api.To(HttpMethod.Patch, Upload).Count);
        Assert.Equal("cli.network", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain("login", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_that_gets_shorter_during_the_upload_stops_it()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows lets nobody write to a file the upload holds open.
            return;
        }

        var path = Large(TusUpload.Threshold + 1);
        var patches = 0;
        _cli.Api.On(HttpMethod.Patch, Upload, sent =>
        {
            Assert.True(++patches < 10, "The upload goes on with empty chunks.");
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                file.SetLength(TusUpload.ChunkSize);
            }

            return Empty(204, ("Upload-Offset", Number(TusUpload.ChunkSize)));
        });

        Assert.Equal(6, await _cli.RunAsync("storage", "cp", "video.mp4", "avatars:", "--json"));

        Assert.Equal(1, patches);
        Assert.Equal("cli.input_invalid", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("changed during the upload", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    // ---- AC-18: download ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Cp_downloads_a_file_named_by_name()
    {
        _cli.Api.On(HttpMethod.Get, $"{Files}?prefix=2026%2Fme.png&limit=200", 200, Page(Stored("2026/me.png"), Stored("2026/me.png.bak", OtherId)));
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}/content", _ => Bytes([1, 2, 3, 4, 5], "image/png"));

        Assert.Equal(0, await _cli.RunAsync("storage", "cp", "avatars:2026/me.png", "."));
        Assert.Equal([1, 2, 3, 4, 5], File.ReadAllBytes(Path.Combine(_cli.Work, "me.png")));
        Assert.Empty(Directory.GetFiles(_cli.Work, "*.part"));
        Assert.Contains("Downloaded 2026/me.png (5 B) to ", _cli.Out, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(_cli.Work, "copy.png"), "old");
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}", 200, Stored("2026/me.png"));
        Assert.Equal(0, await _cli.RunAsync("storage", "cp", $"avatars:{FileId}", "copy.png"));
        Assert.Equal(5, new FileInfo(Path.Combine(_cli.Work, "copy.png")).Length);
    }

    [Fact]
    public async Task Cp_writes_bytes_to_standard_output()
    {
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}", 200, Stored("me.png"));
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}/content", _ => Bytes([9, 8, 7]));

        Assert.Equal(0, await _cli.RunAsync("storage", "cp", $"avatars:{FileId}", "-"));
        Assert.Equal([9, 8, 7], _cli.OutBytes.ToArray());
        Assert.Equal(2, await _cli.RunAsync("storage", "cp", $"avatars:{FileId}", "-", "--json"));
    }

    [Fact]
    public async Task A_name_that_matches_none_or_two_files_is_refused()
    {
        _cli.Api.On(HttpMethod.Get, $"{Files}?prefix=me.png&limit=200", _ => Json(200, Page(Stored("me.png.bak"))), _ => Json(200, Page(Stored("me.png"), Stored("me.png", OtherId))));

        Assert.Equal(5, await _cli.RunAsync("storage", "cp", "avatars:me.png", ".", "--json"));
        Assert.Equal("cli.file_not_found", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(2, await _cli.RunAsync("storage", "cp", "avatars:me.png", ".", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.file_ambiguous", error["code"]!.GetValue<string>());
        Assert.Contains(OtherId, error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Api.To(HttpMethod.Get, $"{Files}/{FileId}/content"));
    }

    [Fact]
    public async Task A_download_refuses_an_unsafe_name_and_a_missing_folder()
    {
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}", 200, Stored("CON"));
        Assert.Equal(6, await _cli.RunAsync("storage", "cp", $"avatars:{FileId}", "."));
        _cli.Api.On(HttpMethod.Get, $"{Files}/{OtherId}", 200, Stored("me.png", OtherId));
        Assert.Equal(6, await _cli.RunAsync("storage", "cp", $"avatars:{OtherId}", "nowhere/me.png"));
        Assert.Empty(_cli.Api.To(HttpMethod.Get, $"{Files}/{OtherId}/content"));
    }

    [Fact]
    public async Task A_broken_download_leaves_the_old_file_and_no_part()
    {
        File.WriteAllText(Path.Combine(_cli.Work, "me.png"), "old");
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}", 200, Stored("me.png"));
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}/content", Broken);

        Assert.NotEqual(0, await _cli.RunAsync("storage", "cp", $"avatars:{FileId}", "me.png"));
        Assert.Equal("old", File.ReadAllText(Path.Combine(_cli.Work, "me.png")));
        Assert.Empty(Directory.GetFiles(_cli.Work, "*.part", SearchOption.AllDirectories).Concat(Directory.GetFiles(_cli.Work, ".me.png.*")));
    }

    [Theory]
    [InlineData("me.png")]
    [InlineData("-")]
    public async Task A_connection_that_breaks_off_in_the_body_is_cli_network(string target)
    {
        // A real socket: what .NET throws for a body cut short is the point here.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var served = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
            await using var stream = peer.GetStream();
            var request = new byte[4096];
            _ = await stream.ReadAsync(request, TestContext.Current.CancellationToken);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n" + new string('x', 50)), TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);
        using var http = new HttpClient();
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}", 200, Stored("me.png"));
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}/content",
            _ => http.GetAsync(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"), HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult());

        Assert.Equal(9, await _cli.RunAsync("storage", "cp", $"avatars:{FileId}", target));

        await served;
        Assert.Contains("(cli.network)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("The download broke off. Try again.", _cli.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_cli.Work));
    }

    [Fact]
    public async Task A_disk_that_takes_no_more_is_not_called_a_network_error()
    {
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}", 200, Stored("me.png"));
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}/content", _ => Bytes([1, 2, 3]));
        _cli.Stdout = () => new FullStream();

        Assert.Equal(1, await _cli.RunAsync("storage", "cp", $"avatars:{FileId}", "-"));

        Assert.Contains("(cli.write_failed)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("No space left on device", _cli.Error, StringComparison.Ordinal);
    }

    private sealed class FullStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("No space left on device");
    }

    // ---- rm and sign --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Rm_confirms_then_deletes_each_file()
    {
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}", 200, Stored("me.png"));
        _cli.Api.On(HttpMethod.Get, $"{Files}/{OtherId}", 200, Stored("you.png", OtherId));

        Assert.Equal(8, await _cli.RunAsync("storage", "rm", $"avatars:{FileId}", "--json"));
        Assert.Equal("cli.confirmation_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.To(HttpMethod.Delete, $"{Files}/{FileId}"));

        _cli.Terminal = true;
        _cli.Input = "yes\n";
        Assert.Equal(8, await _cli.RunAsync("storage", "rm", $"avatars:{FileId}", $"avatars:{OtherId}"));
        Assert.Contains("Deleting 2 files cannot be undone. Type delete to confirm:", _cli.Error, StringComparison.Ordinal);

        _cli.Input = "delete\n";
        _cli.Api.On(HttpMethod.Delete, $"{Files}/{FileId}", _ => Empty(204));
        _cli.Api.On(HttpMethod.Delete, $"{Files}/{OtherId}", _ => Empty(204));
        Assert.Equal(0, await _cli.RunAsync("storage", "rm", $"avatars:{FileId}", $"avatars:{OtherId}"));
        Assert.Contains($"Deleted avatars:me.png ({FileId}).", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"Deleted avatars:you.png ({OtherId}).", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rm_dry_run_asks_nothing()
    {
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}", 200, Stored("me.png"));
        _cli.Api.On(HttpMethod.Delete, $"{Files}/{FileId}", 200, """{"dry_run":true,"status":204,"result":null}""");
        Assert.Equal(0, await _cli.RunAsync("storage", "rm", $"avatars:{FileId}", "--dry-run"));
        Assert.Equal("true", _cli.Api.Requests[^1].Header("Orvano-Dry-Run"));
        Assert.StartsWith("Dry run: would delete avatars:me.png", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sign_sends_the_transform_as_query_parameters()
    {
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}", 200, Stored("me.png"));
        _cli.Api.On(HttpMethod.Get, $"{Files}/{FileId}/url?expires_in=600&w=200&h=100&fit=cover&format=webp&q=80", 200,
            """{"url":"https://orvano.test/v1/storage/s/abc","expires_at":"2026-12-08T12:10:00Z"}""");

        Assert.Equal(0, await _cli.RunAsync("storage", "sign", $"avatars:{FileId}", "--expires-in", "600", "--width", "200", "--height", "100", "--fit", "cover",
            "--format", "webp", "--quality", "80"));
        Assert.Equal("https://orvano.test/v1/storage/s/abc", _cli.Out.Trim());
        Assert.Equal(2, await _cli.RunAsync("storage", "sign", $"avatars:{FileId}", "--fit", "stretch"));
    }
}
