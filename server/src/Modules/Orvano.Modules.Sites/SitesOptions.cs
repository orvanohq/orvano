using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Modules.Sites.Serving;

namespace Orvano.Modules.Sites;

/// <summary>The <c>Sites</c> settings (spec 0076, "Configuration required"), validated at startup.</summary>
internal sealed class SitesOptions
{
    public const string Section = "Sites";

    /// <summary>The sites domain as an origin, such as <c>https://sites.example.com</c>; empty serves no site and answers <c>url</c> null.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The absolute folder the blobs and scratch files live in. Compose: <c>ORVANO_SITES_PATH</c>.</summary>
    public string RootPath { get; set; } = "/var/lib/orvano/sites";

    /// <summary>Sites per project: 1 to 1,000, default 20.</summary>
    public int MaxPerProject { get; set; } = 20;

    public SiteDeploymentOptions Deployments { get; set; } = new();

    public SiteUploadOptions Uploads { get; set; } = new();

    public SiteEnvOptions Env { get; set; } = new();

    public SiteServeOptions Serve { get; set; } = new();

    public SiteTlsOptions Tls { get; set; } = new();
}

/// <summary>The <c>Sites:Deployments</c> settings.</summary>
internal sealed class SiteDeploymentOptions
{
    /// <summary>Deployments per site: 1 to 100,000, default 1,000.</summary>
    public int MaxPerSite { get; set; } = 1_000;
}

/// <summary>The <c>Sites:Uploads</c> settings.</summary>
internal sealed class SiteUploadOptions
{
    public const long Mib = 1024L * 1024;

    /// <summary>The largest upload in MiB: 1 to 5,120, default 100.</summary>
    public int MaxUploadMb { get; set; } = 100;

    /// <summary>The inflated bytes of one deployment's files in MiB: 1 to 10,240, default 512.</summary>
    public int MaxSiteMb { get; set; } = 512;

    /// <summary>Entries of one archive: 1 to 100,000, default 20,000.</summary>
    public int MaxFiles { get; set; } = 20_000;

    /// <summary>Unique stored bytes of a project's sites in MiB: at least <see cref="MaxSiteMb"/>, at most 1,048,576, default 5,120.</summary>
    public int MaxStoredMbPerProject { get; set; } = 5_120;

    /// <summary>File rows of a project's deployments: at least <see cref="MaxFiles"/>, at most 100,000,000, default 2,000,000.</summary>
    public int MaxFileRowsPerProject { get; set; } = 2_000_000;

    /// <summary>Uploads at once on this process: 1 to 64, default 4.</summary>
    public int MaxConcurrent { get; set; } = 4;

    /// <summary>Uploads at once of one project on this process: 1 to <see cref="MaxConcurrent"/>, default 2.</summary>
    public int MaxConcurrentPerProject { get; set; } = 2;

    /// <summary>How long one upload may take: 1 to 60 minutes, default 10 minutes.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(10);

    public long MaxUploadBytes => MaxUploadMb * Mib;

    public long MaxSiteBytes => MaxSiteMb * Mib;

    public long MaxStoredBytesPerProject => MaxStoredMbPerProject * Mib;
}

/// <summary>The <c>Sites:Env</c> settings.</summary>
internal sealed class SiteEnvOptions
{
    /// <summary>Names per environment: 1 to 1,000, default 100.</summary>
    public int MaxVars { get; set; } = 100;

    /// <summary>Bytes of names and values per environment: 1,024 to 262,144, default 32,768.</summary>
    public int MaxBytes { get; set; } = 32_768;
}

/// <summary>The <c>Sites:Serve</c> settings.</summary>
internal sealed class SiteServeOptions
{
    /// <summary>How long a route (hit or miss) is kept in memory: 0 to 60 seconds, default 5.</summary>
    public int RouteCacheSeconds { get; set; } = 5;

    /// <summary>Routes kept: 100 to 1,000,000, default 10,000.</summary>
    public int RouteCacheEntries { get; set; } = 10_000;

    /// <summary>File paths kept across deployments' manifests: at least <c>Sites:Uploads:MaxFiles</c>, at most 10,000,000, default 100,000.</summary>
    public int ManifestCacheFiles { get; set; } = 100_000;
}

/// <summary>The <c>Sites:Tls</c> settings.</summary>
internal sealed class SiteTlsOptions
{
    /// <summary>Whether the TLS ask approves preview addresses on a public sites domain (each takes its own certificate). Default false.</summary>
    public bool AskPreviews { get; set; }
}

/// <summary>Checks the <c>Sites</c> settings; each error names its setting.</summary>
internal sealed class SitesOptionsValidator(IOptions<PublicUrlOptions> publicUrl) : IValidateOptions<SitesOptions>
{
    public ValidateOptionsResult Validate(string? name, SitesOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (!string.IsNullOrEmpty(options.BaseUrl))
        {
            if (!SitesBase.TryParse(options.BaseUrl, out var sites, out var reason))
            {
                errors.Add($"The setting Sites:BaseUrl (ORVANO_SITES_DOMAIN in Compose) {reason}");
            }
            else if (PublicUrl.TryNormalize(publicUrl.Value.PublicUrl, out var origin, out _)
                && Uri.TryCreate(origin, UriKind.Absolute, out var api) && sites!.Overlaps(api.IdnHost))
            {
                errors.Add($"The setting Sites:BaseUrl must not share a host name with {PublicUrlOptions.Setting}: the public URL's host may not equal the sites host or lie under it, so the console never serves as a site.");
            }
        }

        if (string.IsNullOrWhiteSpace(options.RootPath) || !Path.IsPathFullyQualified(options.RootPath))
        {
            errors.Add("The setting Sites:RootPath (ORVANO_SITES_PATH in Compose) must be an absolute folder path.");
        }

        Range(errors, "Sites:MaxPerProject", options.MaxPerProject, 1, 1_000);
        Range(errors, "Sites:Deployments:MaxPerSite", options.Deployments.MaxPerSite, 1, 100_000);
        var uploads = options.Uploads;
        Range(errors, "Sites:Uploads:MaxUploadMb", uploads.MaxUploadMb, 1, 5_120);
        Range(errors, "Sites:Uploads:MaxSiteMb", uploads.MaxSiteMb, 1, 10_240);
        Range(errors, "Sites:Uploads:MaxFiles", uploads.MaxFiles, 1, 100_000);
        Range(errors, "Sites:Uploads:MaxStoredMbPerProject", uploads.MaxStoredMbPerProject, uploads.MaxSiteMb, 1_048_576);
        Range(errors, "Sites:Uploads:MaxFileRowsPerProject", uploads.MaxFileRowsPerProject, uploads.MaxFiles, 100_000_000);
        Range(errors, "Sites:Uploads:MaxConcurrent", uploads.MaxConcurrent, 1, 64);
        Range(errors, "Sites:Uploads:MaxConcurrentPerProject", uploads.MaxConcurrentPerProject, 1, uploads.MaxConcurrent);
        if (uploads.Timeout < TimeSpan.FromMinutes(1) || uploads.Timeout > TimeSpan.FromMinutes(60))
        {
            errors.Add("The setting Sites:Uploads:Timeout must be between 00:01:00 and 01:00:00.");
        }

        Range(errors, "Sites:Env:MaxVars", options.Env.MaxVars, 1, 1_000);
        Range(errors, "Sites:Env:MaxBytes", options.Env.MaxBytes, 1_024, 262_144);
        Range(errors, "Sites:Serve:RouteCacheSeconds", options.Serve.RouteCacheSeconds, 0, 60);
        Range(errors, "Sites:Serve:RouteCacheEntries", options.Serve.RouteCacheEntries, 100, 1_000_000);
        Range(errors, "Sites:Serve:ManifestCacheFiles", options.Serve.ManifestCacheFiles, uploads.MaxFiles, 10_000_000);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void Range(List<string> errors, string setting, long value, long min, long max)
    {
        if (value < min || value > max)
        {
            errors.Add($"The setting {setting} must be between {min} and {max}.");
        }
    }
}
