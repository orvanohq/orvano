using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Storage;

/// <summary>
/// Sends a large file over tus (spec 0045, spec 0070 AC-17): the create, then appends of <see cref="ChunkSize"/>
/// bytes. A chunk is tried up to five times; after a dropped connection, a <c>5xx</c>, a <c>423</c> or a <c>429</c> it
/// waits and asks <c>HEAD</c> where the upload stands, and a <c>409</c> offset mismatch goes on from the offset it names.
/// </summary>
internal sealed class TusUpload(CliContext context, ApiClient api, ProjectRef project)
{
    /// <summary>Above this many bytes a file goes over tus (the SDKs' threshold, spec 0045 AC-20).</summary>
    public const long Threshold = 10L * 1024 * 1024;

    /// <summary>The bytes of one append.</summary>
    public const int ChunkSize = 8 * 1024 * 1024;

    /// <summary>The waits before the second to fifth try of a chunk, when the server gives no <c>Retry-After</c>.</summary>
    public static readonly TimeSpan[] Waits = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    private const string Version = "1.0.0";

    /// <summary>
    /// Uploads <paramref name="file"/> as <paramref name="name"/> and answers the stored file, or, for a dry run, the
    /// create's dry run answer (nothing is stored).
    /// </summary>
    public async Task<JsonNode?> SendAsync(string bucket, string file, string name, string? metadata, CancellationToken cancellationToken)
    {
        var length = new FileInfo(file).Length;
        var uploads = $"/v1/storage/buckets/{Uri.EscapeDataString(bucket)}/uploads";
        var pairs = new List<string> { "name " + Base64(name), "filetype " + Base64(MimeTypes.For(file)) };
        if (metadata is not null)
        {
            pairs.Add("metadata " + Base64(metadata));
        }

        var create = await api.RawAsync(HttpMethod.Post, uploads, null, Options(TimeSpan.FromSeconds(30), context.DryRun) with
        {
            Headers =
            [
                new("Tus-Resumable", Version),
                new("Upload-Length", length.ToString(CultureInfo.InvariantCulture)),
                new("Upload-Metadata", string.Join(',', pairs)),
            ],
            Retry = true,
        }, cancellationToken).ConfigureAwait(false);
        if (context.DryRun)
        {
            return string.IsNullOrWhiteSpace(create.Text) ? null : JsonNode.Parse(create.Text);
        }

        var location = create.Header("Location");
        if (location is null || !location.StartsWith(uploads + "/", StringComparison.Ordinal))
        {
            throw CliErrors.Unexpected($"{api.BaseUrl} answered the upload with no upload address.", create.Status);
        }

        long offset = 0;
        var finished = length == 0;
        var buffer = new byte[ChunkSize];
        var attempt = 0;
        await using (var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            while (!finished)
            {
                source.Position = offset;
                var wanted = (int)Math.Min(ChunkSize, length - offset);
                var count = await source.ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                if (count < wanted)
                {
                    throw CliErrors.InputInvalid($"{file} changed during the upload: it is shorter now. Nothing was stored.", "Upload it again once nothing writes to it.");
                }

                var sent = offset;
                RawAnswer? answer = null;
                CliException? failure = null;
                try
                {
                    answer = await api.RawAsync(HttpMethod.Patch, location, () => Chunk(buffer, count), Options(ChunkTimeout(count), false) with
                    {
                        Headers = [new("Tus-Resumable", Version), new("Upload-Offset", sent.ToString(CultureInfo.InvariantCulture))],
                    }, cancellationToken, problems: true).ConfigureAwait(false);
                    failure = answer.Problem;
                }
                catch (NotSentException e)
                {
                    failure = e.Error;
                }
                catch (CliException e) when (e.Code is "cli.network" or "cli.timeout")
                {
                    failure = e;
                }

                if (failure is null)
                {
                    offset = Offset(answer!, length);
                    finished = answer!.Header("Orvano-File-Id") is not null || offset == length;
                    attempt = offset > sent ? 0 : attempt;
                    continue;
                }

                if (failure.Code == "storage.upload_finished")
                {
                    break;
                }

                if (failure.Code == "storage.upload_offset_mismatch" && answer?.Header("Upload-Offset") is { } named
                    && long.TryParse(named, NumberStyles.None, CultureInfo.InvariantCulture, out var server) && server <= length)
                {
                    offset = server;
                    finished = server == length;
                    attempt++;
                    if (attempt > Waits.Length)
                    {
                        throw failure;
                    }

                    continue;
                }

                if (!Resumable(failure) || attempt >= Waits.Length)
                {
                    throw failure;
                }

                var wait = failure.RetryAfter is { } seconds && seconds <= ApiClient.MaxRetryAfterSeconds ? TimeSpan.FromSeconds(seconds) : Waits[attempt];
                attempt++;
                context.Output.Notice($"The upload of {name} was interrupted at {sent} of {length} bytes; trying again in {wait.TotalSeconds:0}s.");
                await context.Host.Delay(wait, cancellationToken).ConfigureAwait(false);
                var head = await api.RawAsync(HttpMethod.Head, location, null, Options(TimeSpan.FromSeconds(30), false) with
                {
                    Headers = [new("Tus-Resumable", Version)],
                    Retry = true,
                }, cancellationToken).ConfigureAwait(false);
                offset = Offset(head, length);
                attempt = offset > sent ? 0 : attempt;
                finished = head.Header("Orvano-File-Id") is not null || offset == length;
            }
        }

        // The finished upload names its file (bucket_upload.get).
        var uploadId = location[(location.LastIndexOf('/') + 1)..];
        var read = await api.RawAsync(HttpMethod.Get, $"{uploads}/{Uri.EscapeDataString(uploadId)}", null, DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
        var upload = Core.Operations.OperationOutput.ParseObject(read, api.BaseUrl);
        return upload["file"] is JsonObject stored
            ? stored.DeepClone()
            : throw CliErrors.Unexpected("The upload finished, but its file was deleted before it could be read.", read.Status);
    }

    private CallOptions Options(TimeSpan timeout, bool dryRun) => new()
    {
        Project = project.Id,
        Idempotent = false,
        Retry = false,
        DryRun = dryRun,
        Timeout = timeout,
    };

    /// <summary>A chunk may take 30 seconds plus its size at 32 KiB per second.</summary>
    public static TimeSpan ChunkTimeout(long bytes) => ApiClient.DefaultTimeout + TimeSpan.FromSeconds(bytes / (32.0 * 1024));

    private static ByteArrayContent Chunk(byte[] buffer, int count)
    {
        var content = new ByteArrayContent(buffer, 0, count);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
        return content;
    }

    private static bool Resumable(CliException failure) =>
        failure.Code is "cli.network" or "cli.timeout" || failure.Status is 423 or 429 || failure.Status is >= 500 and not 501;

    private long Offset(RawAnswer answer, long length) =>
        answer.Header("Upload-Offset") is { } value && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) && offset <= length
            ? offset
            : throw CliErrors.Unexpected($"{api.BaseUrl} answered the upload with no usable Upload-Offset.", answer.Status);

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
}
