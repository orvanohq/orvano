using Microsoft.Extensions.Options;

namespace Orvano.Modules.Storage;

/// <summary>The <c>Storage</c> settings (spec 0041, "Configuration required"), validated at startup.</summary>
internal sealed class StorageOptions
{
    public const string Section = "Storage";

    public const long MiB = 1024L * 1024;

    public const long GiB = 1024L * MiB;

    /// <summary>The folder file bytes live under: an absolute path, default <c>/var/lib/orvano/storage</c> (Compose <c>ORVANO_STORAGE_PATH</c>).</summary>
    public string RootPath { get; set; } = "/var/lib/orvano/storage";

    /// <summary>The largest file one upload request takes: 1 MiB to 5 GiB, default 100 MiB. Larger files need resumable uploads (44).</summary>
    public long MaxUploadSize { get; set; } = 100 * MiB;

    /// <summary>The largest <c>max_file_size</c> a bucket may set: 1 MiB to 1 TiB, default 5 GiB.</summary>
    public long MaxFileSize { get; set; } = 5 * GiB;

    /// <summary>Buckets one project may hold: 1 to 10,000, default 100.</summary>
    public int MaxBucketsPerProject { get; set; } = 100;

    /// <summary>Signed file links (spec 0043).</summary>
    public SignedUrlOptions SignedUrls { get; set; } = new();

    /// <summary>Resumable uploads (spec 0045).</summary>
    public UploadOptions Uploads { get; set; } = new();

    /// <summary>A new bucket's <c>max_file_size</c> when the create names none: the smaller of 50 MiB and <see cref="MaxFileSize"/>.</summary>
    public long DefaultBucketFileSize => Math.Min(50 * MiB, MaxFileSize);
}

/// <summary>The <c>Storage:SignedUrls</c> settings (spec 0043, "Configuration required").</summary>
internal sealed class SignedUrlOptions
{
    /// <summary>A link's lifetime when <c>expires_in</c> is left out: 1 minute to <see cref="MaxLifetime"/>, default 1 hour.</summary>
    public TimeSpan DefaultLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The longest lifetime a link may ask for: 1 minute to 30 days, default 7 days.</summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromDays(7);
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

/// <summary>Checks the <c>Storage</c> settings.</summary>
internal sealed class StorageOptionsValidator : IValidateOptions<StorageOptions>
{
    public ValidateOptionsResult Validate(string? name, StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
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

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
