using Microsoft.Extensions.Options;

namespace Orvano.Modules.Storage;

/// <summary>The <c>Storage</c> settings (spec 0041, "Configuration required"), validated at startup.</summary>
internal sealed class StorageOptions
{
    public const string Section = "Storage";

    public const long MiB = 1024L * 1024;

    public const long GiB = 1024L * MiB;

    /// <summary>The local disk backend (the default).</summary>
    public const string LocalBackend = "local";

    /// <summary>The S3 compatible backend (spec 0047).</summary>
    public const string S3Backend = "s3";

    /// <summary>Where file bytes live (spec 0047): <c>local</c> (the default) or <c>s3</c>. Compose <c>ORVANO_STORAGE_BACKEND</c>.</summary>
    public string Backend { get; set; } = LocalBackend;

    /// <summary>
    /// Skips the startup sample check (spec 0047, AC-10) that refuses to start when the newest files' bytes are not in the
    /// store; never the marker check. For an operator who knows the bytes are gone. Default false.
    /// </summary>
    public bool AllowMissingFiles { get; set; }

    /// <summary>The S3 store (spec 0047), read only when <see cref="Backend"/> is <c>s3</c>.</summary>
    public S3Options S3 { get; set; } = new();

    /// <summary>Whether the S3 store is chosen.</summary>
    public bool UsesS3 => string.Equals(Backend, S3Backend, StringComparison.Ordinal);

    /// <summary>
    /// The folder file bytes live under on the local backend, and the work folder for staged writes and unfinished
    /// uploads on both (spec 0047): an absolute path, default <c>/var/lib/orvano/storage</c> (Compose <c>ORVANO_STORAGE_PATH</c>).
    /// </summary>
    public string RootPath { get; set; } = "/var/lib/orvano/storage";

    /// <summary>The largest file one upload request takes: 1 MiB to 5 GiB, default 100 MiB. Larger files need resumable uploads (44).</summary>
    public long MaxUploadSize { get; set; } = 100 * MiB;

    /// <summary>The largest <c>max_file_size</c> a bucket may set: 1 MiB to 1 TiB, default 5 GiB.</summary>
    public long MaxFileSize { get; set; } = 5 * GiB;

    /// <summary>Buckets one project may hold: 1 to 10,000, default 100.</summary>
    public int MaxBucketsPerProject { get; set; } = 100;

    /// <summary>Signed file links (spec 0043).</summary>
    public SignedUrlOptions SignedUrls { get; set; } = new();

    /// <summary>The links a row answers for its file columns (spec 0051).</summary>
    public RowLinkOptions RowLinks { get; set; } = new();

    /// <summary>Resumable uploads (spec 0045).</summary>
    public UploadOptions Uploads { get; set; } = new();

    /// <summary>Image transforms (spec 0049).</summary>
    public TransformOptions Transforms { get; set; } = new();

    /// <summary>The transform cache folder (spec 0049): <see cref="TransformOptions.CachePath"/>, else <c>&lt;RootPath&gt;/cache</c>.</summary>
    public string TransformCachePath => Path.GetFullPath(string.IsNullOrWhiteSpace(Transforms.CachePath) ? Path.Combine(RootPath, "cache") : Transforms.CachePath);

    /// <summary>A new bucket's <c>max_file_size</c> when the create names none: the smaller of 50 MiB and <see cref="MaxFileSize"/>.</summary>
    public long DefaultBucketFileSize => Math.Min(50 * MiB, MaxFileSize);
}

/// <summary>The <c>Storage:S3</c> settings (spec 0047, "Configuration required").</summary>
internal sealed partial class S3Options
{
    /// <summary>The store's endpoint, such as <c>https://&lt;account&gt;.r2.cloudflarestorage.com</c>; empty for AWS S3. Compose <c>ORVANO_S3_ENDPOINT</c>.</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>The region; required without <see cref="ServiceUrl"/>, else the signing region (default <c>us-east-1</c>). Compose <c>ORVANO_S3_REGION</c>.</summary>
    public string? Region { get; set; }

    /// <summary>The bucket the bytes go to; one bucket per Orvano database. Compose <c>ORVANO_S3_BUCKET</c>.</summary>
    public string? Bucket { get; set; }

    /// <summary>The access key ID; set with <see cref="SecretAccessKey"/>, or leave both empty for the AWS default credential chain.</summary>
    public string? AccessKeyId { get; set; }

    /// <summary>The secret access key. Never logged or echoed.</summary>
    public string? SecretAccessKey { get; set; }

    /// <summary>Path style addressing (<c>endpoint/bucket/key</c>); default true with a <see cref="ServiceUrl"/>, false for AWS.</summary>
    public bool? ForcePathStyle { get; set; }

    /// <summary>Allows an <c>http</c> <see cref="ServiceUrl"/> on a host other than loopback (a private network). Default false.</summary>
    public bool AllowHttp { get; set; }

    /// <summary>Sends the SHA-256 Orvano computed as <c>x-amz-checksum-sha256</c> on a single <c>PUT</c>; false sends <c>Content-MD5</c> instead. Default true.</summary>
    public bool Sha256Checksums { get; set; } = true;

    /// <summary>The signing region: <see cref="Region"/>, else <c>us-east-1</c>.</summary>
    public string SigningRegion => string.IsNullOrWhiteSpace(Region) ? "us-east-1" : Region;

    /// <summary>Whether path style addressing is used.</summary>
    public bool UsesPathStyle => ForcePathStyle ?? !string.IsNullOrWhiteSpace(ServiceUrl);

    /// <summary>Whether a key pair is configured (else the AWS default credential chain).</summary>
    public bool HasKeys => !string.IsNullOrEmpty(AccessKeyId);

    // S3 bucket naming rules: 3 to 63 characters, lowercase letters, digits, dots and hyphens, starting and ending with a letter or digit.
    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    public static partial System.Text.RegularExpressions.Regex BucketGrammar();

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9-]{1,40}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    public static partial System.Text.RegularExpressions.Regex RegionGrammar();

    /// <summary>The settings' problems, naming each setting and never a key or secret.</summary>
    public IEnumerable<string> Problems()
    {
        if (string.IsNullOrWhiteSpace(Bucket))
        {
            yield return "The setting Storage:S3:Bucket is required when Storage:Backend is s3.";
        }
        else if (!BucketGrammar().IsMatch(Bucket) || Bucket.Contains("..", StringComparison.Ordinal))
        {
            yield return $"The setting Storage:S3:Bucket must be an S3 bucket name (3 to 63 lowercase letters, digits, dots and hyphens), not '{Bucket}'.";
        }

        if (!string.IsNullOrWhiteSpace(Region) && !RegionGrammar().IsMatch(Region))
        {
            yield return $"The setting Storage:S3:Region must be a region name such as us-east-1 or auto, not '{Region}'.";
        }

        if (string.IsNullOrWhiteSpace(ServiceUrl))
        {
            if (string.IsNullOrWhiteSpace(Region))
            {
                yield return "The setting Storage:S3:Region is required when Storage:S3:ServiceUrl is empty (AWS S3).";
            }
        }
        else if (!Uri.TryCreate(ServiceUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(url.UserInfo) || url.AbsolutePath is not ("/" or "") || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment))
        {
            // The value may hold credentials (user info), so it is not echoed.
            yield return "The setting Storage:S3:ServiceUrl must be an absolute http or https URL with no path, query or user name, such as https://s3.example.com.";
        }
        else if (url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback && !AllowHttp)
        {
            yield return $"The setting Storage:S3:ServiceUrl must use https ({url.Host} is not a loopback host); set Storage:S3:AllowHttp to true only for a private network you trust.";
        }

        if (string.IsNullOrEmpty(AccessKeyId) != string.IsNullOrEmpty(SecretAccessKey))
        {
            yield return "The settings Storage:S3:AccessKeyId and Storage:S3:SecretAccessKey must be set together, or both left empty for the AWS default credential chain.";
        }
    }
}

/// <summary>The <c>Storage:SignedUrls</c> settings (spec 0043, "Configuration required").</summary>
internal sealed class SignedUrlOptions
{
    /// <summary>A link's lifetime when <c>expires_in</c> is left out: 1 minute to <see cref="MaxLifetime"/>, default 1 hour.</summary>
    public TimeSpan DefaultLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The longest lifetime a link may ask for: 1 minute to 30 days, default 7 days.</summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromDays(7);
}

/// <summary>The <c>Storage:RowLinks</c> settings (spec 0051, AC-18).</summary>
internal sealed class RowLinkOptions
{
    /// <summary>The shortest a row's signed link lives: 1 minute to <c>Storage:SignedUrls:MaxLifetime</c>, default 1 hour.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The step every expiry is rounded up to, so reads within one step get the same link: 1 second to 1 hour, default 5 minutes.</summary>
    public TimeSpan Step { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>The <c>Storage:Uploads</c> settings (spec 0045, "Configuration required").</summary>
internal sealed class UploadOptions
{
    /// <summary>How long an unfinished upload lives after its create or its last append that moved it: 1 hour to 7 days, default 24 hours.</summary>
    public TimeSpan IdleLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The longest an upload lives after its create, however often it moves: <see cref="IdleLifetime"/> to 30 days, default 7 days.</summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Unfinished uploads one creator may hold in a project: 1 to 1,000, default 20.</summary>
    public int MaxPerCaller { get; set; } = 20;

    /// <summary>Unfinished uploads one project may hold: 1 to 100,000, default 1,000.</summary>
    public int MaxPerProject { get; set; } = 1_000;

    /// <summary>The sum of the declared lengths of a project's unfinished uploads: 1 GiB to 1 PiB, default 100 GiB.</summary>
    public long MaxPendingBytesPerProject { get; set; } = 100 * StorageOptions.GiB;
}

/// <summary>The <c>Storage:Transforms</c> settings (spec 0049, "Configuration required").</summary>
internal sealed class TransformOptions
{
    /// <summary>Whether transforms run at all; off answers storage.transform_unsupported. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The largest source file a transform reads: 1 MiB to 1 GiB, default 50 MiB.</summary>
    public long MaxInputBytes { get; set; } = 50 * StorageOptions.MiB;

    /// <summary>The largest source image (width times height) a transform decodes: 1,000,000 to 268,435,456, default 25,000,000.</summary>
    public long MaxInputPixels { get; set; } = 25_000_000;

    /// <summary>The largest w or h: 16 to 16,384, default 4,096.</summary>
    public int MaxOutputDimension { get; set; } = 4_096;

    /// <summary>The largest output (width times height): 65,536 to 268,435,456, default 16,777,216.</summary>
    public long MaxOutputPixels { get; set; } = 16_777_216;

    /// <summary>Transforms that decode and encode at once: 1 to 64, default 2.</summary>
    public int MaxConcurrent { get; set; } = 2;

    /// <summary>How long a transform waits for a slot: whole seconds from 1 to 60, default 10 seconds.</summary>
    public TimeSpan QueueTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The cache folder: empty for <c>&lt;RootPath&gt;/cache</c>, else an absolute path outside <c>RootPath/projects</c> and <c>RootPath/tmp</c>.</summary>
    public string? CachePath { get; set; }

    /// <summary>The cache's size cap in bytes: 0 (no cache) or 16 MiB to 10 TiB, default 1 GiB.</summary>
    public long CacheMaxBytes { get; set; } = StorageOptions.GiB;

    /// <summary>Below this free space on the cache volume nothing new is cached: 0 to 1 TiB, default 1 GiB.</summary>
    public long CacheMinFreeBytes { get; set; } = StorageOptions.GiB;
}

/// <summary>Checks the <c>Storage</c> settings.</summary>
internal sealed class StorageOptionsValidator : IValidateOptions<StorageOptions>
{
    public ValidateOptionsResult Validate(string? name, StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.Backend is not (StorageOptions.LocalBackend or StorageOptions.S3Backend))
        {
            errors.Add($"The setting Storage:Backend must be local or s3, not '{options.Backend}'.");
        }
        else if (options.UsesS3)
        {
            errors.AddRange(options.S3.Problems());
        }

        if (string.IsNullOrWhiteSpace(options.RootPath) || !Path.IsPathFullyQualified(options.RootPath))
        {
            errors.Add($"The setting Storage:RootPath must be an absolute path, not '{options.RootPath}'.");
        }

        if (options.MaxUploadSize < StorageOptions.MiB || options.MaxUploadSize > 5 * StorageOptions.GiB)
        {
            errors.Add("The setting Storage:MaxUploadSize must be between 1048576 (1 MiB) and 5368709120 (5 GiB).");
        }

        if (options.MaxFileSize < StorageOptions.MiB || options.MaxFileSize > 1024 * StorageOptions.GiB)
        {
            errors.Add("The setting Storage:MaxFileSize must be between 1048576 (1 MiB) and 1099511627776 (1 TiB).");
        }

        if (options.MaxBucketsPerProject is < 1 or > 10_000)
        {
            errors.Add("The setting Storage:MaxBucketsPerProject must be between 1 and 10000.");
        }

        var links = options.SignedUrls;
        if (links.MaxLifetime < TimeSpan.FromMinutes(1) || links.MaxLifetime > TimeSpan.FromDays(30) || links.MaxLifetime.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            errors.Add("The setting Storage:SignedUrls:MaxLifetime must be whole seconds between 00:01:00 (1 minute) and 30.00:00:00 (30 days).");
        }
        else if (links.DefaultLifetime < TimeSpan.FromMinutes(1) || links.DefaultLifetime > links.MaxLifetime || links.DefaultLifetime.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            errors.Add("The setting Storage:SignedUrls:DefaultLifetime must be whole seconds between 00:01:00 (1 minute) and Storage:SignedUrls:MaxLifetime.");
        }

        var rowLinks = options.RowLinks;
        if (rowLinks.Step < TimeSpan.FromSeconds(1) || rowLinks.Step > TimeSpan.FromHours(1) || rowLinks.Step.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            errors.Add("The setting Storage:RowLinks:Step must be whole seconds between 00:00:01 (1 second) and 01:00:00 (1 hour).");
        }
        else if (rowLinks.Lifetime < TimeSpan.FromMinutes(1) || rowLinks.Lifetime.Ticks % TimeSpan.TicksPerSecond != 0
            || rowLinks.Lifetime + rowLinks.Step > links.MaxLifetime)
        {
            errors.Add("The settings Storage:RowLinks:Lifetime and Storage:RowLinks:Step must be whole seconds, Lifetime at least 00:01:00 (1 minute), "
                + "and Lifetime plus Step at most Storage:SignedUrls:MaxLifetime.");
        }

        var uploads = options.Uploads;
        if (uploads.IdleLifetime < TimeSpan.FromHours(1) || uploads.IdleLifetime > TimeSpan.FromDays(7) || uploads.IdleLifetime.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            errors.Add("The setting Storage:Uploads:IdleLifetime must be whole seconds between 01:00:00 (1 hour) and 7.00:00:00 (7 days).");
        }
        else if (uploads.MaxLifetime < uploads.IdleLifetime || uploads.MaxLifetime > TimeSpan.FromDays(30) || uploads.MaxLifetime.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            errors.Add("The setting Storage:Uploads:MaxLifetime must be whole seconds between Storage:Uploads:IdleLifetime and 30.00:00:00 (30 days).");
        }

        if (uploads.MaxPerCaller is < 1 or > 1_000)
        {
            errors.Add("The setting Storage:Uploads:MaxPerCaller must be between 1 and 1000.");
        }

        if (uploads.MaxPerProject is < 1 or > 100_000)
        {
            errors.Add("The setting Storage:Uploads:MaxPerProject must be between 1 and 100000.");
        }

        if (uploads.MaxPendingBytesPerProject < StorageOptions.GiB || uploads.MaxPendingBytesPerProject > 1024L * 1024 * StorageOptions.GiB)
        {
            errors.Add("The setting Storage:Uploads:MaxPendingBytesPerProject must be between 1073741824 (1 GiB) and 1125899906842624 (1 PiB).");
        }

        errors.AddRange(TransformProblems(options));
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static IEnumerable<string> TransformProblems(StorageOptions options)
    {
        var transforms = options.Transforms;
        if (transforms.MaxInputBytes < StorageOptions.MiB || transforms.MaxInputBytes > StorageOptions.GiB)
        {
            yield return "The setting Storage:Transforms:MaxInputBytes must be between 1048576 (1 MiB) and 1073741824 (1 GiB).";
        }

        if (transforms.MaxInputPixels is < 1_000_000 or > 268_435_456)
        {
            yield return "The setting Storage:Transforms:MaxInputPixels must be between 1000000 and 268435456.";
        }

        if (transforms.MaxOutputDimension is < 16 or > 16_384)
        {
            yield return "The setting Storage:Transforms:MaxOutputDimension must be between 16 and 16384.";
        }

        if (transforms.MaxOutputPixels is < 65_536 or > 268_435_456)
        {
            yield return "The setting Storage:Transforms:MaxOutputPixels must be between 65536 and 268435456.";
        }

        if (transforms.MaxConcurrent is < 1 or > 64)
        {
            yield return "The setting Storage:Transforms:MaxConcurrent must be between 1 and 64.";
        }

        if (transforms.QueueTimeout < TimeSpan.FromSeconds(1) || transforms.QueueTimeout > TimeSpan.FromSeconds(60) || transforms.QueueTimeout.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            yield return "The setting Storage:Transforms:QueueTimeout must be whole seconds between 00:00:01 and 00:01:00.";
        }

        if (transforms.CacheMaxBytes != 0 && (transforms.CacheMaxBytes < 16 * StorageOptions.MiB || transforms.CacheMaxBytes > 10L * 1024 * StorageOptions.GiB))
        {
            yield return "The setting Storage:Transforms:CacheMaxBytes must be 0 (no cache) or between 16777216 (16 MiB) and 10995116277760 (10 TiB).";
        }

        if (transforms.CacheMinFreeBytes < 0 || transforms.CacheMinFreeBytes > 1024 * StorageOptions.GiB)
        {
            yield return "The setting Storage:Transforms:CacheMinFreeBytes must be between 0 and 1099511627776 (1 TiB).";
        }

        if (!string.IsNullOrWhiteSpace(transforms.CachePath))
        {
            if (!Path.IsPathFullyQualified(transforms.CachePath))
            {
                yield return $"The setting Storage:Transforms:CachePath must be an absolute path, not '{transforms.CachePath}'.";
            }
            else if (!string.IsNullOrWhiteSpace(options.RootPath) && Path.IsPathFullyQualified(options.RootPath))
            {
                var cache = Trimmed(Path.GetFullPath(transforms.CachePath));
                var root = Trimmed(Path.GetFullPath(options.RootPath));
                if (string.Equals(cache, root, StringComparison.Ordinal) || IsInside(cache, Path.Combine(root, "projects")) || IsInside(cache, Path.Combine(root, "tmp")))
                {
                    yield return "The setting Storage:Transforms:CachePath must not be Storage:RootPath itself nor inside its projects or tmp folders.";
                }
            }
        }
    }

    private static string Trimmed(string path) => path.Length > 1 ? path.TrimEnd(Path.DirectorySeparatorChar) : path;

    private static bool IsInside(string path, string folder) =>
        string.Equals(path, folder, StringComparison.Ordinal) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
