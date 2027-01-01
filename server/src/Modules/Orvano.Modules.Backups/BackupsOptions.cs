using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Scheduling;

namespace Orvano.Modules.Backups;

/// <summary>The <c>Backups</c> settings (spec 0092, "Configuration required"), validated at startup.</summary>
internal sealed class BackupsOptions
{
    public const string Section = "Backups";

    public const string LocalTarget = "local";

    public const string S3Target = "s3";

    /// <summary>Whether the nightly backup runs and backups may be requested. Default true. Compose <c>ORVANO_BACKUPS_ENABLED</c>.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The nightly backup's cron, five fields. Default <c>0 2 * * *</c>. Compose <c>ORVANO_BACKUP_SCHEDULE</c>.</summary>
    public string Schedule { get; set; } = "0 2 * * *";

    /// <summary>The schedule's IANA time zone. Default <c>UTC</c>. Compose <c>ORVANO_BACKUP_TIME_ZONE</c>.</summary>
    public string TimeZone { get; set; } = "UTC";

    /// <summary>How many days a backup is kept: 1 to 365, default 7. Compose <c>ORVANO_BACKUP_RETENTION_DAYS</c>.</summary>
    public int RetentionDays { get; set; } = 7;

    /// <summary>The longest a backup or restore may run: 10 minutes to 24 hours, default 6 hours.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromHours(6);

    /// <summary>Where backups go: <c>local</c> (default) or <c>s3</c>. Compose <c>ORVANO_BACKUP_TARGET</c>.</summary>
    public string Target { get; set; } = LocalTarget;

    /// <summary>The local target's folder inside the container, also the work folder (<c>tmp/</c>) of every target. Default <c>/var/lib/orvano/backups</c>.</summary>
    public string LocalPath { get; set; } = "/var/lib/orvano/backups";

    /// <summary>The <c>Backups:Local</c> settings.</summary>
    public BackupLocalOptions Local { get; set; } = new();

    /// <summary>The <c>Backups:S3</c> settings.</summary>
    public BackupS3Options S3 { get; set; } = new();

    /// <summary>The folder holding <c>bin/pg_dump</c>, <c>bin/pg_restore</c> and their <c>lib/</c>. Default <c>/opt/orvano/pgtools</c>.</summary>
    public string PgToolsPath { get; set; } = "/opt/orvano/pgtools";

    /// <summary>The database an instance restore connects to while it drops and creates Orvano's. Default <c>postgres</c>.</summary>
    public string MaintenanceDatabase { get; set; } = "postgres";

    public bool UsesS3 => string.Equals(Target, S3Target, StringComparison.Ordinal);

    /// <summary>The work folder for downloads and restores: <c>&lt;LocalPath&gt;/tmp</c>.</summary>
    public string WorkPath => Path.Combine(LocalPath, "tmp");

    /// <summary>The local folder as people see it: the host folder Compose mounts, else <see cref="LocalPath"/>.</summary>
    public string Folder => string.IsNullOrWhiteSpace(Local.DisplayPath) ? LocalPath : Local.DisplayPath;

    /// <summary>Where backups are, as people see it: the host folder, or <c>s3://bucket/prefix</c>. Never a credential.</summary>
    public string Location => UsesS3 ? $"s3://{S3.Bucket}/{S3.Prefix}" : Folder;

    /// <summary>The parsed schedule (valid once the settings passed their check).</summary>
    public CronSchedule ParsedSchedule => CronSchedule.Parse(Schedule, TimeZone);
}

/// <summary>The <c>Backups:Local</c> settings.</summary>
internal sealed class BackupLocalOptions
{
    /// <summary>The host folder the local target is mounted from, shown to people (Compose passes <c>ORVANO_BACKUP_PATH</c>).</summary>
    public string? DisplayPath { get; set; }
}

/// <summary>The <c>Backups:S3</c> settings: a bucket of the backups' own (spec 0092, AC-4).</summary>
internal sealed partial class BackupS3Options
{
    /// <summary>The store's endpoint; empty for AWS S3. Compose <c>ORVANO_BACKUP_S3_ENDPOINT</c>.</summary>
    public string? ServiceUrl { get; set; }

    /// <summary>The region; required without <see cref="ServiceUrl"/>. Compose <c>ORVANO_BACKUP_S3_REGION</c>.</summary>
    public string? Region { get; set; }

    /// <summary>The bucket; never the storage bucket. Compose <c>ORVANO_BACKUP_S3_BUCKET</c>.</summary>
    public string? Bucket { get; set; }

    /// <summary>The key prefix, empty or ending in <c>/</c>. Compose <c>ORVANO_BACKUP_S3_PREFIX</c>.</summary>
    public string Prefix { get; set; } = "";

    /// <summary>The access key ID. Compose <c>ORVANO_BACKUP_S3_ACCESS_KEY_ID</c>.</summary>
    public string? AccessKeyId { get; set; }

    /// <summary>The secret access key. Never logged or echoed. Compose <c>ORVANO_BACKUP_S3_SECRET_ACCESS_KEY</c>.</summary>
    public string? SecretAccessKey { get; set; }

    /// <summary>Path style addressing; default true with a <see cref="ServiceUrl"/>.</summary>
    public bool? ForcePathStyle { get; set; }

    /// <summary>Allows an <c>http</c> <see cref="ServiceUrl"/> on a host other than loopback. Default false.</summary>
    public bool AllowHttp { get; set; }

    public string SigningRegion => string.IsNullOrWhiteSpace(Region) ? "us-east-1" : Region;

    public bool UsesPathStyle => ForcePathStyle ?? !string.IsNullOrWhiteSpace(ServiceUrl);

    public bool HasKeys => !string.IsNullOrEmpty(AccessKeyId);

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    public static partial System.Text.RegularExpressions.Regex BucketGrammar();

    [System.Text.RegularExpressions.GeneratedRegex("^([A-Za-z0-9!_.*'()-]+/)*\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    public static partial System.Text.RegularExpressions.Regex PrefixGrammar();
}

/// <summary>Checks the <c>Backups</c> settings; each error names its setting and never a secret.</summary>
internal sealed class BackupsOptionsValidator(IConfiguration configuration) : IValidateOptions<BackupsOptions>
{
    public ValidateOptionsResult Validate(string? name, BackupsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (!CronSchedule.TryParse(options.Schedule, options.TimeZone, out _, out var cronError))
        {
            errors.Add($"The settings Backups:Schedule and Backups:TimeZone (ORVANO_BACKUP_SCHEDULE, ORVANO_BACKUP_TIME_ZONE) must be a five field cron and an IANA time zone: {cronError}");
        }

        if (options.RetentionDays is < 1 or > 365)
        {
            errors.Add("The setting Backups:RetentionDays (ORVANO_BACKUP_RETENTION_DAYS) must be between 1 and 365.");
        }

        if (options.Timeout < TimeSpan.FromMinutes(10) || options.Timeout > TimeSpan.FromHours(24))
        {
            errors.Add("The setting Backups:Timeout must be between 00:10:00 and 1.00:00:00.");
        }

        if (options.Target is not (BackupsOptions.LocalTarget or BackupsOptions.S3Target))
        {
            errors.Add("The setting Backups:Target (ORVANO_BACKUP_TARGET) must be local or s3.");
        }

        if (string.IsNullOrWhiteSpace(options.LocalPath) || !Path.IsPathFullyQualified(options.LocalPath))
        {
            errors.Add("The setting Backups:LocalPath must be an absolute folder path.");
        }

        if (string.IsNullOrWhiteSpace(options.PgToolsPath) || !Path.IsPathFullyQualified(options.PgToolsPath))
        {
            errors.Add("The setting Backups:PgToolsPath must be an absolute folder path.");
        }

        if (string.IsNullOrWhiteSpace(options.MaintenanceDatabase))
        {
            errors.Add("The setting Backups:MaintenanceDatabase must name a database, such as postgres.");
        }

        if (options.UsesS3)
        {
            errors.AddRange(S3Problems(options.S3));
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private IEnumerable<string> S3Problems(BackupS3Options s3)
    {
        if (string.IsNullOrWhiteSpace(s3.Bucket))
        {
            yield return "The setting Backups:S3:Bucket (ORVANO_BACKUP_S3_BUCKET) is required when Backups:Target is s3.";
        }
        else if (!BackupS3Options.BucketGrammar().IsMatch(s3.Bucket) || s3.Bucket.Contains("..", StringComparison.Ordinal))
        {
            yield return $"The setting Backups:S3:Bucket must be an S3 bucket name (3 to 63 lowercase letters, digits, dots and hyphens), not '{s3.Bucket}'.";
        }
        else if (string.Equals(configuration["Storage:Backend"], "s3", StringComparison.Ordinal)
            && string.Equals(configuration["Storage:S3:Bucket"], s3.Bucket, StringComparison.Ordinal)
            && string.Equals(Endpoint(configuration["Storage:S3:ServiceUrl"]), Endpoint(s3.ServiceUrl), StringComparison.OrdinalIgnoreCase))
        {
            yield return "The setting Backups:S3:Bucket must not be the storage bucket (Storage:S3:Bucket): use a bucket of the backups' own, so deleting files never deletes a backup.";
        }

        if (!BackupS3Options.PrefixGrammar().IsMatch(s3.Prefix ?? ""))
        {
            yield return "The setting Backups:S3:Prefix (ORVANO_BACKUP_S3_PREFIX) must be empty or folder names each ending in /, such as orvano/.";
        }

        if (string.IsNullOrWhiteSpace(s3.ServiceUrl))
        {
            if (string.IsNullOrWhiteSpace(s3.Region))
            {
                yield return "The setting Backups:S3:Region (ORVANO_BACKUP_S3_REGION) is required when Backups:S3:ServiceUrl is empty (AWS S3).";
            }
        }
        else if (!Uri.TryCreate(s3.ServiceUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(url.UserInfo) || url.AbsolutePath is not ("/" or "") || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment))
        {
            yield return "The setting Backups:S3:ServiceUrl (ORVANO_BACKUP_S3_ENDPOINT) must be an absolute http or https URL with no path, query or user name.";
        }
        else if (url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback && !s3.AllowHttp)
        {
            yield return $"The setting Backups:S3:ServiceUrl must use https ({url.Host} is not a loopback host); set Backups:S3:AllowHttp (ORVANO_BACKUP_S3_ALLOW_HTTP) to true only for a private network you trust.";
        }

        if (string.IsNullOrEmpty(s3.AccessKeyId) != string.IsNullOrEmpty(s3.SecretAccessKey))
        {
            yield return "The settings Backups:S3:AccessKeyId and Backups:S3:SecretAccessKey must be set together, or both left empty for the AWS default credential chain.";
        }
    }

    private static string Endpoint(string? serviceUrl) =>
        string.IsNullOrWhiteSpace(serviceUrl) ? "aws" : Uri.TryCreate(serviceUrl, UriKind.Absolute, out var url) ? url.GetLeftPart(UriPartial.Authority) : serviceUrl;
}
