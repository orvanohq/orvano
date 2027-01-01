using System.CommandLine;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;
using Orvano.Cli.Core.Operations;

namespace Orvano.Cli.Commands.Storage;

/// <summary>
/// <c>orvano storage ls|cp|rm|sign</c> (spec 0070, AC-15 to AC-19): files moved between the disk and a bucket by
/// name. The generated <c>storage buckets</c> and <c>storage files</c> commands sit beside them.
/// </summary>
internal static class StorageCommands
{
    /// <summary>The most files one <c>cp --recursive</c> sends.</summary>
    public const int MaxRecursiveFiles = 1000;

    /// <summary>The page <c>storage ls</c> prints without <c>--all</c>.</summary>
    public const int ListPage = 100;

    /// <summary>How long a download may go with no byte before it fails.</summary>
    public static readonly TimeSpan DownloadIdle = TimeSpan.FromSeconds(60);

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static Command Create(CliHost host)
    {
        var lsTarget = new Argument<string?>("target") { Description = "<bucket>:[<prefix>] to list a folder of a bucket. Leave it out to list the buckets.", Arity = ArgumentArity.ZeroOrOne };
        var lsAll = new Option<bool>("--all") { Description = "Read every page." };
        var lsCursor = new Option<string?>("--cursor") { Description = "Where the page starts: the cursor the page before named." };
        var ls = new Command("ls", "List the buckets, or one level of folders and files in a bucket.") { lsTarget, lsAll, lsCursor };
        ls.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            ListAsync(context, parse.GetValue(lsTarget), parse.GetValue(lsAll), parse.GetValue(lsCursor), cancellationToken)));

        var cpSource = new Argument<string>("source") { Description = "A local path, or <bucket>:<path> to download." };
        var cpTarget = new Argument<string>("target") { Description = "<bucket>:[<path>] to upload, or a local path (- for standard output) to download." };
        var recursive = new Option<bool>("--recursive", "-r") { Description = "Upload every file under a local folder." };
        var metadata = new Option<string?>("--metadata") { Description = "The uploaded file's metadata, a JSON object." };
        var cp = new Command("cp", "Upload a file or folder to a bucket, or download a file from one.") { cpSource, cpTarget, recursive, metadata };
        cp.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            CopyAsync(context, parse.GetValue(cpSource)!, parse.GetValue(cpTarget)!, parse.GetValue(recursive), parse.GetValue(metadata), cancellationToken)));

        var rmTargets = new Argument<string[]>("target") { Description = "<bucket>:<path> of each file to delete, by name or ID.", Arity = ArgumentArity.OneOrMore };
        var yes = new Option<bool>("--yes") { Description = "Delete without asking for confirmation." };
        var rm = new Command("rm", "Delete files from a bucket.") { rmTargets, yes };
        rm.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            RemoveAsync(context, parse.GetValue(rmTargets)!, parse.GetValue(yes), cancellationToken)));

        var signTarget = new Argument<string>("target") { Description = "<bucket>:<path> of the file, by name or ID." };
        var expiresIn = new Option<long?>("--expires-in") { Description = "How many seconds the link works (the server's default when left out)." };
        var width = new Option<int?>("--width") { Description = "Resize an image to this width in pixels." };
        var height = new Option<int?>("--height") { Description = "Resize an image to this height in pixels." };
        var fit = new Option<string?>("--fit") { Description = "How a resized image fits: cover, contain or fill." };
        fit.AcceptOnlyFromAmong("cover", "contain", "fill");
        var format = new Option<string?>("--format") { Description = "The image format: origin, jpeg, png or webp." };
        format.AcceptOnlyFromAmong("origin", "jpeg", "png", "webp");
        var quality = new Option<int?>("--quality") { Description = "The image quality, 1 to 100." };
        var sign = new Command("sign", "Print a signed link to a file, optionally with an image transform.") { signTarget, expiresIn, width, height, fit, format, quality };
        sign.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            SignAsync(context, parse.GetValue(signTarget)!, new SignOptions(parse.GetValue(expiresIn), parse.GetValue(width), parse.GetValue(height), parse.GetValue(fit),
                parse.GetValue(format), parse.GetValue(quality)), cancellationToken)));

        return new Command("storage", "Buckets and files of the project in use: list, copy, delete and sign links.") { ls, cp, rm, sign };
    }

    private sealed record SignOptions(long? ExpiresIn, int? Width, int? Height, string? Fit, string? Format, int? Quality);

    // ---- storage ls --------------------------------------------------------------------------------------------------

    private static async Task ListAsync(CliContext context, string? target, bool all, string? cursor, CancellationToken cancellationToken)
    {
        RemotePath? remote = null;
        if (target is not null)
        {
            remote = RemotePath.Parse(target) ?? throw CliErrors.Usage($"{target} is not <bucket>:[<prefix>].", "Name a bucket with a colon after it, such as avatars: or avatars:2026/.");
        }

        if (all && cursor is not null)
        {
            throw CliErrors.Usage("--all reads every page from the start, so it takes no --cursor.");
        }

        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        if (remote is null)
        {
            var buckets = await AllPagesAsync(api, project, "/v1/storage/buckets", null, cancellationToken).ConfigureAwait(false);
            context.Output.Result(new JsonObject { ["project"] = Project(project), ["data"] = buckets }, output =>
            {
                if (buckets.Count == 0)
                {
                    output.WriteLine("Nothing here yet.");
                    return;
                }

                output.WriteLine("NAME\tPUBLIC\tMAX FILE SIZE\tALLOWED TYPES");
                foreach (var bucket in buckets.OfType<JsonObject>())
                {
                    output.WriteLine(string.Join('\t', Text(bucket["name"]), bucket["public"]?.GetValue<bool>() == true ? "yes" : "no",
                        bucket["max_file_size"] is JsonValue max ? Size(max.GetValue<long>()) : "-",
                        bucket["allowed_mime_types"] is JsonArray { Count: > 0 } types ? string.Join(", ", types.Select(Text)) : "any"));
                }
            });
            return;
        }

        var prefix = remote.Path.Length > 0 && !remote.Path.EndsWith('/') ? remote.Path + "/" : remote.Path;
        var path = $"/v1/storage/buckets/{Uri.EscapeDataString(remote.Bucket)}/browse";
        var query = prefix.Length > 0 ? $"prefix={Uri.EscapeDataString(prefix)}" : null;
        JsonArray entries;
        string? next = null;
        if (all)
        {
            entries = await AllPagesAsync(api, project, path, query, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var page = await GetAsync(api, project, $"{path}?{Join(query, $"limit={ListPage}", cursor is null ? null : $"cursor={Uri.EscapeDataString(cursor)}")}", cancellationToken)
                .ConfigureAwait(false);
            entries = page["data"] as JsonArray ?? [];
            next = page["next_cursor"]?.GetValue<string>();
            page.Remove("data");
        }

        var result = new JsonObject
        {
            ["project"] = Project(project),
            ["bucket"] = remote.Bucket,
            ["prefix"] = prefix,
            ["data"] = entries,
            ["next_cursor"] = next,
        };
        context.Output.Result(result, output =>
        {
            if (entries.Count == 0)
            {
                output.WriteLine("Nothing here yet.");
                return;
            }

            output.WriteLine("KIND\tNAME\tSIZE\tID\tUPDATED");
            foreach (var entry in entries.OfType<JsonObject>())
            {
                var file = entry["file"] as JsonObject;
                var folder = Text(entry["kind"]) == "folder";
                output.WriteLine(string.Join('\t', Text(entry["kind"]), Text(entry["name"]) + (folder ? "/" : ""),
                    file?["size"] is JsonValue size ? Size(size.GetValue<long>()) : "-", Text(file?["id"]), Text(file?["updated_at"])));
            }
        });
        if (next is not null)
        {
            context.Output.Notice($"More results: run it again with --cursor {next}, or with --all.");
        }
    }

    // ---- storage cp --------------------------------------------------------------------------------------------------

    private static async Task CopyAsync(CliContext context, string source, string target, bool recursive, string? metadata, CancellationToken cancellationToken)
    {
        var from = RemotePath.Parse(source);
        var to = RemotePath.Parse(target);
        if ((from is null) == (to is null))
        {
            throw CliErrors.Usage($"orvano storage cp {source} {target} names {(from is null ? "no" : "two")} remote paths.",
                "One side must be <bucket>:<path> and the other a local path.");
        }

        if (metadata is not null && !IsObject(metadata))
        {
            throw CliErrors.Usage("--metadata must be a JSON object, such as {\"alt\": \"A red bike\"}.");
        }

        if (to is { IsFileId: true } && metadata is not null)
        {
            throw CliErrors.Usage($"--metadata is for a new file, and {to} replaces the content of one that is there.", "Leave out --metadata: a replace keeps the metadata the file has.");
        }

        if (to is not null)
        {
            await UploadAsync(context, source, to, recursive, metadata, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (recursive || metadata is not null)
            {
                throw CliErrors.Usage("--recursive and --metadata are for uploads.", "Download one file at a time.");
            }

            await DownloadAsync(context, from!, target, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task UploadAsync(CliContext context, string source, RemotePath to, bool recursive, string? metadata, CancellationToken cancellationToken)
    {
        var local = Path.GetFullPath(ExpandHome(context, source), context.Host.WorkingDirectory);
        var files = new List<(string Path, string Name)>();
        if (Directory.Exists(local))
        {
            if (!recursive)
            {
                throw CliErrors.Usage($"{source} is a folder.", "Pass --recursive to upload every file in it.");
            }

            if (to.IsFileId)
            {
                throw CliErrors.Usage("A folder cannot replace one file.", "Name a bucket and an optional prefix, such as avatars: or avatars:2026/.");
            }

            var prefix = to.Path.Length > 0 && !to.Path.EndsWith('/') ? to.Path + "/" : to.Path;
            foreach (var relative in Walk(context, local))
            {
                files.Add((Path.Combine(local, relative), prefix + relative.Replace(Path.DirectorySeparatorChar, '/').Normalize(NormalizationForm.FormC)));
            }

            if (files.Count > MaxRecursiveFiles)
            {
                throw CliErrors.InputInvalid($"{source} holds {files.Count} files; one upload sends at most {MaxRecursiveFiles}.", "Upload its folders one at a time.");
            }

            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        }
        else if (File.Exists(local))
        {
            var fileName = Path.GetFileName(local).Normalize(NormalizationForm.FormC);
            files.Add((local, to.Path.Length == 0 ? fileName : to.Path.EndsWith('/') ? to.Path + fileName : to.Path));
        }
        else
        {
            throw CliErrors.InputInvalid($"{source} does not exist.", "Check the path. A local path that holds a colon starts with ./ so it is not read as <bucket>:<path>.");
        }

        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var stored = new JsonArray();
        foreach (var (path, name) in files)
        {
            try
            {
                stored.Add(await UploadOneAsync(context, api, project, to, path, name, metadata, cancellationToken).ConfigureAwait(false));
            }
            catch (CliException) when (stored.Count > 0)
            {
                context.Output.Notice($"Stopped after {stored.Count} of {files.Count} files. Already uploaded: {string.Join(", ", stored.Select(f => Text(f?["name"])))}.");
                throw;
            }
        }

        var result = new JsonObject { ["project"] = Project(project), ["bucket"] = to.Bucket, ["files"] = stored };
        if (context.DryRun)
        {
            result["dry_run"] = true;
        }

        context.Output.Result(result, output =>
        {
            for (var i = 0; i < files.Count; i++)
            {
                var size = new FileInfo(files[i].Path).Length;
                output.WriteLine(context.DryRun
                    ? $"Dry run: would upload {files[i].Name} ({Size(size)}). Nothing was stored."
                    : $"Uploaded {Text(stored[i]?["name"])} ({Size(size)}) as {Text(stored[i]?["id"])}.");
            }
        });
    }

    private static async Task<JsonNode?> UploadOneAsync(CliContext context, ApiClient api, ProjectRef project, RemotePath to, string path, string name, string? metadata,
        CancellationToken cancellationToken)
    {
        var bucket = Uri.EscapeDataString(to.Bucket);
        var size = new FileInfo(path).Length;
        var options = DbCommands.InProject(project) with { DryRun = context.DryRun, Timeout = TusUpload.ChunkTimeout(size) };
        if (to.IsFileId)
        {
            var replaced = await api.RawAsync(HttpMethod.Post, $"/v1/storage/buckets/{bucket}/files/{Uri.EscapeDataString(to.Path)}/content",
                () => Form(path, Path.GetFileName(path), null, null), options, cancellationToken).ConfigureAwait(false);
            return Answer(replaced, context.DryRun);
        }

        if (size > TusUpload.Threshold)
        {
            return await new TusUpload(context, api, project).SendAsync(to.Bucket, path, name, metadata, cancellationToken).ConfigureAwait(false);
        }

        var uploaded = await api.RawAsync(HttpMethod.Post, $"/v1/storage/buckets/{bucket}/files", () => Form(path, Path.GetFileName(path), name, metadata), options,
            cancellationToken).ConfigureAwait(false);
        return Answer(uploaded, context.DryRun);
    }

    /// <summary>The stored file of an answer, or a dry run's <c>result</c>.</summary>
    private static JsonNode? Answer(RawAnswer answer, bool dryRun)
    {
        var node = string.IsNullOrWhiteSpace(answer.Text) ? null : JsonNode.Parse(answer.Text);
        return dryRun && node is JsonObject envelope && envelope.ContainsKey("dry_run") ? envelope["result"]?.DeepClone() : node;
    }

    /// <summary>The multipart body of an upload or a replace, opened fresh for each attempt.</summary>
    private static MultipartFormDataContent Form(string path, string fileName, string? name, string? metadata)
    {
        var form = new MultipartFormDataContent();
        var file = new StreamContent(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        file.Headers.ContentType = new MediaTypeHeaderValue(MimeTypes.For(path));
        form.Add(file, "file", fileName);
        if (name is not null)
        {
            form.Add(new StringContent(name, Encoding.UTF8), "name");
        }

        if (metadata is not null)
        {
            form.Add(new StringContent(metadata, Encoding.UTF8, "application/json"), "metadata");
        }

        return form;
    }

    /// <summary>Every regular file under <paramref name="root"/>, relative to it; symbolic links are skipped with a warning.</summary>
    private static List<string> Walk(CliContext context, string root)
    {
        var found = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null)
                {
                    context.Output.Notice($"Skipped {Path.GetRelativePath(root, entry.FullName)}: it is a symbolic link.");
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    pending.Push(entry.FullName);
                }
                else if (entry is FileInfo)
                {
                    found.Add(Path.GetRelativePath(root, entry.FullName));
                    if (found.Count > MaxRecursiveFiles)
                    {
                        return found;
                    }
                }
            }
        }

        return found;
    }

    private static async Task DownloadAsync(CliContext context, RemotePath from, string target, CancellationToken cancellationToken)
    {
        var toStdout = target == "-";
        if (toStdout && context.Json)
        {
            throw CliErrors.Usage("--json and - both write to standard output.", "Download to a file, or leave out --json.");
        }

        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var file = await ResolveAsync(api, project, from, cancellationToken).ConfigureAwait(false);
        var id = Text(file["id"]);
        var name = Text(file["name"]);
        var size = file["size"]?.GetValue<long>() ?? 0;
        string? destination = null;
        if (!toStdout)
        {
            var full = Path.GetFullPath(ExpandHome(context, target), context.Host.WorkingDirectory);
            destination = Directory.Exists(full) || target.EndsWith('/') || target.EndsWith(Path.DirectorySeparatorChar)
                ? Path.Combine(full, LocalName(name))
                : full;
        }

        if (context.DryRun)
        {
            context.Output.Result(new JsonObject { ["dry_run"] = true, ["project"] = Project(project), ["bucket"] = from.Bucket, ["file"] = file, ["path"] = destination },
                output => output.WriteLine($"Dry run: would download {name} ({Size(size)}) to {destination ?? "standard output"}. Nothing was written."));
            return;
        }

        var path = $"/v1/storage/buckets/{Uri.EscapeDataString(from.Bucket)}/files/{Uri.EscapeDataString(id)}/content";
        if (toStdout)
        {
            try
            {
                await using var stdout = context.Host.OpenStandardOutput();
                await api.DownloadAsync(path, DbCommands.InProject(project), DownloadIdle, (body, token) => body.CopyToAsync(stdout, token), cancellationToken).ConfigureAwait(false);
                await stdout.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException e)
            {
                throw NotWritten("standard output", e);
            }

            return;
        }

        var folder = Path.GetDirectoryName(destination!)!;
        if (!Directory.Exists(folder))
        {
            throw CliErrors.InputInvalid($"The folder {folder} does not exist.", "Create it first, or name another local path.");
        }

        var temporary = Path.Combine(folder, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.part");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await api.DownloadAsync(path, DbCommands.InProject(project), DownloadIdle, (body, token) => body.CopyToAsync(output, token), cancellationToken)
                    .ConfigureAwait(false);
            }

            File.Move(temporary, destination!, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw NotWritten(destination!, e);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        context.Output.Result(new JsonObject { ["project"] = Project(project), ["bucket"] = from.Bucket, ["file"] = file, ["path"] = destination },
            output => output.WriteLine($"Downloaded {name} ({Size(size)}) to {destination}."));
    }

    private static CliException NotWritten(string where, Exception e) =>
        new("cli.write_failed", $"Could not write {where}: {e.Message}", "Check that there is room and that you can write there, then run the command again.", ExitCodes.Failed);

    /// <summary>
    /// The local file name of a download: the stored name's last segment, refused when it could reach outside the
    /// folder or is not a valid name on Windows (spec 0070, Security model).
    /// </summary>
    public static string LocalName(string stored)
    {
        var name = stored[(stored.LastIndexOf('/') + 1)..];
        var stem = name.Split('.')[0];
        if (name.Length == 0 || name is "." or ".." || name.Any(c => c is '\\' or ':' || char.IsControl(c)) || name.EndsWith('.') || name.EndsWith(' ')
            || ReservedNames.Contains(stem))
        {
            throw CliErrors.InputInvalid($"The stored name {stored} is not a safe local file name.", "Name the local file: orvano storage cp <bucket>:<path> <file>.");
        }

        return name;
    }

    // ---- storage rm --------------------------------------------------------------------------------------------------

    private static async Task RemoveAsync(CliContext context, string[] targets, bool yes, CancellationToken cancellationToken)
    {
        var remotes = targets.Select(t => RemotePath.Parse(t) ?? throw CliErrors.Usage($"{t} is not <bucket>:<path>.", "Name each file as <bucket>:<name> or <bucket>:<fil_id>.")).ToList();
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var files = new List<(RemotePath Remote, JsonObject File)>();
        foreach (var remote in remotes)
        {
            files.Add((remote, await ResolveAsync(api, project, remote, cancellationToken).ConfigureAwait(false)));
        }

        if (!yes && !context.DryRun)
        {
            var what = files.Count == 1 ? $"Deleting {files[0].Remote}" : $"Deleting {files.Count} files";
            if (!context.Interactive)
            {
                throw CliErrors.NotConfirmed(what, asked: false);
            }

            if (context.Ask($"{what} cannot be undone. Type delete to confirm: ")?.Trim() != "delete")
            {
                throw CliErrors.NotConfirmed(what, asked: true);
            }
        }

        var deleted = new JsonArray();
        foreach (var (remote, file) in files)
        {
            var id = Text(file["id"]);
            await api.RawAsync(HttpMethod.Delete, $"/v1/storage/buckets/{Uri.EscapeDataString(remote.Bucket)}/files/{Uri.EscapeDataString(id)}", null,
                DbCommands.InProject(project) with { DryRun = context.DryRun }, cancellationToken).ConfigureAwait(false);
            deleted.Add((JsonNode)new JsonObject { ["bucket"] = remote.Bucket, ["id"] = id, ["name"] = file["name"]?.DeepClone() });
        }

        var result = new JsonObject { ["project"] = Project(project), ["deleted"] = deleted };
        if (context.DryRun)
        {
            result["dry_run"] = true;
        }

        context.Output.Result(result, output =>
        {
            foreach (var item in deleted.OfType<JsonObject>())
            {
                output.WriteLine(context.DryRun
                    ? $"Dry run: would delete {Text(item["bucket"])}:{Text(item["name"])} ({Text(item["id"])}). Nothing was deleted."
                    : $"Deleted {Text(item["bucket"])}:{Text(item["name"])} ({Text(item["id"])}).");
            }
        });
    }

    // ---- storage sign ------------------------------------------------------------------------------------------------

    private static async Task SignAsync(CliContext context, string target, SignOptions options, CancellationToken cancellationToken)
    {
        var remote = RemotePath.Parse(target) ?? throw CliErrors.Usage($"{target} is not <bucket>:<path>.", "Name the file as <bucket>:<name> or <bucket>:<fil_id>.");
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var file = await ResolveAsync(api, project, remote, cancellationToken).ConfigureAwait(false);
        var id = Text(file["id"]);
        var query = Join(
            options.ExpiresIn is { } seconds ? $"expires_in={seconds.ToString(CultureInfo.InvariantCulture)}" : null,
            options.Width is { } w ? $"w={w.ToString(CultureInfo.InvariantCulture)}" : null,
            options.Height is { } h ? $"h={h.ToString(CultureInfo.InvariantCulture)}" : null,
            options.Fit is { } fit ? $"fit={fit}" : null,
            options.Format is { } format ? $"format={format}" : null,
            options.Quality is { } q ? $"q={q.ToString(CultureInfo.InvariantCulture)}" : null);
        var signed = await GetAsync(api, project,
            $"/v1/storage/buckets/{Uri.EscapeDataString(remote.Bucket)}/files/{Uri.EscapeDataString(id)}/url{(query is null ? "" : "?" + query)}", cancellationToken).ConfigureAwait(false);
        var result = new JsonObject
        {
            ["project"] = Project(project),
            ["bucket"] = remote.Bucket,
            ["file_id"] = id,
            ["url"] = signed["url"]?.DeepClone(),
            ["expires_at"] = signed["expires_at"]?.DeepClone(),
        };
        context.Output.Result(result, output => output.WriteLine(Text(signed["url"])));
    }

    // ---- shared --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The stored file a remote path names (AC-15): by ID through <c>bucket_file.get</c>, by name through
    /// <c>bucket_file.list</c> with the name as its prefix and an exact match.
    /// </summary>
    public static async Task<JsonObject> ResolveAsync(ApiClient api, ProjectRef project, RemotePath remote, CancellationToken cancellationToken)
    {
        if (remote.Path.Length == 0 || remote.Path.EndsWith('/'))
        {
            throw CliErrors.InputInvalid($"{remote} names a folder, not a file.", "Name one file, such as avatars:me.png.");
        }

        var bucket = Uri.EscapeDataString(remote.Bucket);
        if (remote.IsFileId)
        {
            return await GetAsync(api, project, $"/v1/storage/buckets/{bucket}/files/{Uri.EscapeDataString(remote.Path)}", cancellationToken).ConfigureAwait(false);
        }

        var files = await AllPagesAsync(api, project, $"/v1/storage/buckets/{bucket}/files", $"prefix={Uri.EscapeDataString(remote.Path)}", cancellationToken)
            .ConfigureAwait(false);
        var matches = files.OfType<JsonObject>().Where(f => Text(f["name"]).Normalize(NormalizationForm.FormC) == remote.Path).ToList();
        return matches.Count switch
        {
            0 => throw CliErrors.FileNotFound(remote.Bucket, remote.Path),
            1 => (JsonObject)matches[0].DeepClone(),
            _ => throw CliErrors.FileAmbiguous(remote.Bucket, remote.Path, matches.Select(m => Text(m["id"]))),
        };
    }

    private static async Task<JsonObject> GetAsync(ApiClient api, ProjectRef project, string path, CancellationToken cancellationToken)
    {
        JsonObject? answer = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            var raw = await api.RawAsync(HttpMethod.Get, path, null, DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
            answer = OperationOutput.ParseObject(raw, api.BaseUrl);
        }).ConfigureAwait(false);
        return answer!;
    }

    /// <summary>Every page of a list, 200 at a time.</summary>
    private static async Task<JsonArray> AllPagesAsync(ApiClient api, ProjectRef project, string path, string? query, CancellationToken cancellationToken)
    {
        var all = new JsonArray();
        string? cursor = null;
        do
        {
            var page = await GetAsync(api, project, $"{path}?{Join(query, $"limit={OperationCommand.AllPageSize}", cursor is null ? null : $"cursor={Uri.EscapeDataString(cursor)}")}",
                cancellationToken).ConfigureAwait(false);
            if (page["data"] is JsonArray items)
            {
                foreach (var item in items.ToList())
                {
                    items.Remove(item);
                    all.Add(item);
                }
            }

            cursor = page["next_cursor"] is JsonValue next ? next.GetValue<string>() : null;
        }
        while (cursor is not null);

        return all;
    }

    private static string? Join(params string?[] parts)
    {
        var given = parts.Where(p => p is not null).ToList();
        return given.Count == 0 ? null : string.Join('&', given);
    }

    private static JsonObject Project(ProjectRef project) => new() { ["id"] = project.Id, ["name"] = project.Name };

    private static string Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : node?.ToJsonString() ?? "-";

    private static bool IsObject(string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ExpandHome(CliContext context, string path) =>
        path == "~" ? context.Host.HomeDirectory : path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(context.Host.HomeDirectory, path[2..]) : path;

    /// <summary>A size in bytes, KiB, MiB or GiB.</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KiB",
        < 1024L * 1024 * 1024 => (bytes / 1024.0 / 1024).ToString("0.#", CultureInfo.InvariantCulture) + " MiB",
        _ => (bytes / 1024.0 / 1024 / 1024).ToString("0.#", CultureInfo.InvariantCulture) + " GiB",
    };
}
