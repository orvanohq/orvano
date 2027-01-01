using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Permissions;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Persistence;
using Orvano.Modules.Storage.Transforms;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Storage.Files;

/// <summary>What a browse entry is (spec 0052, AC-2).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageEntryKind>))]
internal enum StorageEntryKind
{
    /// <summary>A folder: the text of one or more file names up to and including the first <c>/</c> after the prefix.</summary>
    [JsonStringEnumMemberName("folder")]
    Folder,

    /// <summary>A file at this level.</summary>
    [JsonStringEnumMemberName("file")]
    File,
}

/// <summary>One entry of a bucket folder level (spec 0052, AC-2).</summary>
/// <param name="Kind">folder or file.</param>
/// <param name="Name">The entry's own name: its path without the folder level of the prefix, and without a folder's trailing slash.</param>
/// <param name="Path">A folder's prefix (ending in a slash), or a file's full name.</param>
/// <param name="File">The file, as bucket_file.get answers it; null for a folder.</param>
/// <param name="ThumbnailUrl">A signed link to a small WebP copy of an image file, when thumbnail was asked for and the file can be transformed; else null.</param>
/// <param name="ThumbnailExpiresAt">When thumbnail_url stops working; null when there is none.</param>
internal sealed record StorageEntry(
    StorageEntryKind Kind, string Name, string Path, StoredFile? File, string? ThumbnailUrl, DateTimeOffset? ThumbnailExpiresAt);

/// <summary>
/// <c>bucket_file.browse</c> (spec 0052, AC-1 to AC-5): one folder level of a bucket for the console, folders and files
/// mixed by name, each folder skipped past by index, with signed thumbnail links for images. Members only (no agent
/// mark), and it writes nothing.
/// </summary>
internal static class FileBrowse
{
    /// <summary>The smallest and largest <c>thumbnail</c> box (AC-4).</summary>
    public const int MinThumbnail = 16;

    /// <summary>The largest <c>thumbnail</c> box (AC-4).</summary>
    public const int MaxThumbnail = 512;

    private static readonly Guid Zero = Guid.Empty;

    /// <summary>Maps <c>GET /v1/storage/buckets/{bucket}/browse</c> on the management bucket group.</summary>
    public static void Map(RouteGroupBuilder buckets)
    {
        buckets.MapGet("/{bucket}/browse", BrowseAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithCursorLimit(FileEndpoints.MaxCursorLength)
            .WithName("bucket_file.browse")
            .WithSummary("List one folder level of a bucket for the console: the folders (name parts up to a slash) and files under a prefix, mixed in name order, with signed thumbnail links for images when thumbnail is set. It writes nothing.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketNotFound);
    }

    private static async Task<Results<Ok<Page<StorageEntry>>, ProblemResult>> BrowseAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        PageRequest page,
        [Description("Only names that start with this text, matched literally (% and _ are not wildcards). Folders are the text up to the next slash after it. At most 1,024 bytes.")]
        [FromQuery(Name = "prefix")] string? prefix,
        [Description("Sign a thumbnail link for each image file: the side of its square box in pixels, 16 to 512 (never above Storage:Transforms:MaxOutputDimension). The link serves a WebP copy cropped to the box.")]
        [FromQuery(Name = "thumbnail")] int? thumbnail,
        HttpContext context,
        StorageDbContext db,
        ICallerDatabase callers,
        IKeyedHash hash,
        PublicUrl publicUrl,
        IOptions<StorageOptions> options,
        TimeProvider time,
        ImageTransforms transforms,
        StorageMetrics metrics,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        if (prefix is not null && !FileNames.IsPrefixAllowed(prefix))
        {
            errors.Add(new FieldError("query", "prefix", "too_long", $"prefix is at most {FileNames.MaxBytes} bytes of UTF-8."));
        }

        if (thumbnail is < MinThumbnail or > MaxThumbnail)
        {
            errors.Add(new FieldError("query", "thumbnail", "out_of_range", $"thumbnail is {MinThumbnail} to {MaxThumbnail} pixels."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        (string Name, Guid Id) start;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || keys[1].ValueKind != JsonValueKind.String
                || !Guid.TryParse(keys[1].GetString(), out var afterId))
            {
                throw PageRequest.InvalidCursor();
            }

            start = (keys[0].GetString()!, afterId);
        }
        else
        {
            start = (prefix ?? "", Zero);
        }

        prefix ??= "";

        // The walk and the file rows come from one snapshot: a file deleted between the two reads would shorten the page,
        // and a short page has no next cursor.
        await using var transaction = await StorageSql.BeginAsync(db, callers, cancellationToken, oneSnapshot: true).ConfigureAwait(false);
        var bucket = await BucketEndpoints.FindAsync(db, bucketName, tracked: false, cancellationToken).ConfigureAwait(false);
        if (bucket is null)
        {
            return BucketEndpoints.NotFound(bucketName);
        }

        var (connection, raw) = StorageSql.Raw(db, transaction);
        var steps = await WalkAsync(connection, raw, bucket, prefix, start, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        var fileIds = steps.Where(s => s.Folder is null).Select(s => FileId.From(s.Id)).ToList();
        var files = await db.Files.AsNoTracking().Where(f => fileIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id.Value, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        // AC-4: one transform for every thumbnail, parsed like a link's query so the signature is the one sign_url makes.
        TransformParams? transform = null;
        long expires = 0;
        if (thumbnail is { } side && transforms.ThumbnailsOn)
        {
            var box = Math.Min(side, transforms.MaxDimension).ToString(System.Globalization.CultureInfo.InvariantCulture);
            transform = TransformParams.Parse(
                [new("w", box), new("h", box), new("fit", "cover"), new("format", "webp"), new("q", "75")],
                transforms.MaxDimension, out _);
            expires = ThumbnailExpiry(time.GetUtcNow(), options.Value.SignedUrls.DefaultLifetime);
        }

        var level = prefix.LastIndexOf('/') + 1;
        var entries = new List<(StorageEntry Entry, string KeyName, Guid KeyId)>(steps.Count);
        foreach (var step in steps)
        {
            if (step.Folder is { } folder)
            {
                entries.Add((new StorageEntry(StorageEntryKind.Folder, folder[level..^1], folder, null, null, null), step.KeyName, step.KeyId));
                continue;
            }

            var file = files[step.Id];
            string? url = null;
            DateTimeOffset? urlExpires = null;
            if (transform is not null && transforms.CanThumbnail(file))
            {
                var signature = SignedLinks.Sign(hash, callers.Project, bucket.Name, file.Id, file.BlobId, expires, transform.LinkText);
                url = $"{publicUrl.Origin}{SignedLinks.PathOf(callers.Project, bucket.Name, file.Id)}?{transform.QueryText}&expires={expires}&signature={signature}";
                urlExpires = DateTimeOffset.FromUnixTimeSeconds(expires);
                metrics.UrlSigned();
            }

            entries.Add((new StorageEntry(StorageEntryKind.File, file.Name[level..], file.Name, StoredFile.From(file, bucket), url, urlExpires), step.KeyName, step.KeyId));
        }

        context.Response.Headers.CacheControl = "no-store";
        var result = page.ToPage(entries, e => [e.KeyName, e.KeyId.ToString()]);
        return TypedResults.Ok(new Page<StorageEntry>([.. result.Data.Select(e => e.Entry)], result.NextCursor));
    }

    /// <summary>
    /// AC-4: now plus the default lifetime, rounded down to a whole 5 minutes when the lifetime is at least 10 minutes,
    /// so browsing the same folder again soon gives the same links.
    /// </summary>
    internal static long ThumbnailExpiry(DateTimeOffset now, TimeSpan lifetime)
    {
        var expires = now.ToUnixTimeSeconds() + (long)lifetime.TotalSeconds;
        return lifetime >= TimeSpan.FromMinutes(10) ? expires - (expires % 300) : expires;
    }

    /// <summary>One step of the walk: a file, or a folder with the key that skips past it.</summary>
    internal sealed record Step(string Name, Guid Id, string? Folder, string KeyName, Guid KeyId);

    /// <summary>
    /// The walk (spec 0052, *Browse walk*): each step reads the next name after the key by index; a name with a slash
    /// after the prefix is a folder, and the next key jumps past every name under it.
    /// </summary>
    private static async Task<List<Step>> WalkAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BucketRecord bucket,
        string prefix, (string Name, Guid Id) start, int limit, CancellationToken cancellationToken)
    {
        const string Next = """
            SELECT f.name, f.id,
                   CASE WHEN strpos(substr(f.name, char_length($3) + 1), '/') > 0
                        THEN left(f.name, char_length($3) + strpos(substr(f.name, char_length($3) + 1), '/')) END AS folder
            FROM storage.files f
            WHERE f.project_id = $1 AND f.bucket_id = $2 AND (f.name, f.id) > ({0}, {1})
            ORDER BY f.name, f.id
            LIMIT 1
            """;
        const string Key = """
            CASE WHEN e.folder IS NULL THEN e.name ELSE left(e.folder, -1) || '0' END COLLATE "C" AS k_name,
            CASE WHEN e.folder IS NULL THEN e.id ELSE '00000000-0000-0000-0000-000000000000'::uuid END AS k_id
            """;
        var sql = $"""
            WITH RECURSIVE walk(n, name, id, folder, k_name, k_id) AS (
                SELECT 1, e.name, e.id, e.folder, {Key}
                FROM ({string.Format(System.Globalization.CultureInfo.InvariantCulture, Next, "$4::text COLLATE \"C\"", "$5::uuid")}) e
                WHERE e.name ^@ ($3::text COLLATE "C")
                UNION ALL
                SELECT w.n + 1, e.name, e.id, e.folder, {Key}
                FROM walk w
                CROSS JOIN LATERAL ({string.Format(System.Globalization.CultureInfo.InvariantCulture, Next, "w.k_name", "w.k_id")}) e
                WHERE w.n < $6 AND e.name ^@ ($3::text COLLATE "C")
            )
            SELECT name, id, folder, k_name, k_id FROM walk ORDER BY n
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = bucket.ProjectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = bucket.Id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = prefix, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = start.Name, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = start.Id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = limit, NpgsqlDbType = NpgsqlDbType.Integer });

        var steps = new List<Step>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            steps.Add(new Step(reader.GetString(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), reader.GetGuid(4)));
        }

        return steps;
    }
}
