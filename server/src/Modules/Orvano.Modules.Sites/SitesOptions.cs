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

    public SiteBuildOptions Builds { get; set; } = new();

    public SiteSsrOptions Ssr { get; set; } = new();

    public SiteDomainOptions Domains { get; set; } = new();

    public SiteGitHubOptions GitHub { get; set; } = new();
}

/// <summary>The <c>Sites:Domains</c> settings (spec 0083, "Configuration required").</summary>
internal sealed class SiteDomainOptions
{
    /// <summary>Custom domains per project: 1 to 1,000, default 20.</summary>
    public int MaxPerProject { get; set; } = 20;

    /// <summary>Whether a special use last label (such as <c>.localhost</c> or <c>.test</c>) is allowed: test hosts and the AppHost only.</summary>
    public bool AllowLocalNames { get; set; }

    /// <summary>The routing <c>CNAME</c> target; empty means the host of <c>Api:PublicUrl</c>.</summary>
    public string? RoutingTarget { get; set; }

    /// <summary>Comma separated IPv4 and IPv6 addresses for apex <c>A</c> and <c>AAAA</c> records; empty names none. Compose: <c>ORVANO_DOMAIN_ROUTING_ADDRESSES</c>.</summary>
    public string? RoutingAddresses { get; set; }

    /// <summary>How often each process reads the domain host set again, in seconds: 1 to 60, default 5.</summary>
    public int RefreshSeconds { get; set; } = 5;

    /// <summary>Domain rows the host set loads: 100 to 10,000,000, default 100,000.</summary>
    public int MaxRoutes { get; set; } = 100_000;

    /// <summary>Seconds between two checks of one domain by verify: 0 to 3,600, default 10.</summary>
    public int VerifyCooldownSeconds { get; set; } = 10;

    /// <summary>Verifies per project a minute on one process: 1 to 10,000, default 30.</summary>
    public int VerifiesPerMinute { get; set; } = 30;

    /// <summary>Minutes between automatic checks of a pending domain: 5 to 1,440, default 15.</summary>
    public int PendingCheckMinutes { get; set; } = 15;

    /// <summary>Hours a pending domain is checked automatically after it became pending: 1 to 720, default 48.</summary>
    public int PendingCheckHours { get; set; } = 48;

    /// <summary>Hours between rechecks of a verified domain: 1 to 168, default 24.</summary>
    public int RecheckHours { get; set; } = 24;

    /// <summary>Hours a verified domain's record may be missing before it goes back to pending: 1 to 720, default 72.</summary>
    public int GraceHours { get; set; } = 72;

    /// <summary>Domains one run of the check job takes: 1 to 10,000, default 500.</summary>
    public int ChecksPerRun { get; set; } = 500;

    public SiteDomainDnsOptions Dns { get; set; } = new();
}

/// <summary>The <c>Sites:Domains:Dns</c> settings: the one resolver every ownership check asks (spec 0083, AC-7).</summary>
internal sealed class SiteDomainDnsOptions
{
    /// <summary>Comma separated <c>address[:port]</c> or <c>name[:port]</c>; empty asks the system's resolvers. Compose: <c>ORVANO_DOMAIN_DNS_SERVERS</c>.</summary>
    public string? Servers { get; set; }

    /// <summary>How long one query may take, in milliseconds: 200 to 30,000, default 3,000; one retry follows a timeout.</summary>
    public int TimeoutMs { get; set; } = 3_000;

    /// <summary>Queries at once on this process: 1 to 256, default 8.</summary>
    public int MaxConcurrent { get; set; } = 8;
}

/// <summary>The <c>Sites:GitHub</c> settings (spec 0087, "Configuration required").</summary>
internal sealed class SiteGitHubOptions
{
    /// <summary>A commit's archive as GitHub sends it, 1 to 1,024 MiB, default 100.</summary>
    public int MaxArchiveMb { get; set; } = 100;

    /// <summary>The archive unpacked, at least the site and source caps, at most 8,192 MiB, default 1,024.</summary>
    public int MaxArchiveInflatedMb { get; set; } = 1_024;

    /// <summary>Entries in the archive, kept or not, 1,000 to 1,000,000, default 100,000.</summary>
    public int MaxArchiveEntries { get; set; } = 100_000;

    /// <summary>Linked sites one push queues, 1 to 10,000, default 200.</summary>
    public int MaxLinksPerPush { get; set; } = 200;

    /// <summary>Aliases a site holds before new branches get none, 1 to 1,000, default 100.</summary>
    public int MaxAliasesPerSite { get; set; } = 100;

    /// <summary>How long a closed preview and its unnamed deployments stay, 1 to 90 days, default 7.</summary>
    public TimeSpan PreviewRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long an unchanged alias stays, at least <see cref="PreviewRetention"/>, at most 365 days, default 30.</summary>
    public TimeSpan IdleAliasRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Deployments one prune run deletes, 10 to 100,000, default 1,000.</summary>
    public int PrunePerRun { get; set; } = 1_000;

    public long MaxArchiveBytes => MaxArchiveMb * SiteUploadOptions.Mib;

    public long MaxArchiveInflatedBytes => MaxArchiveInflatedMb * SiteUploadOptions.Mib;
}

/// <summary>The <c>Sites:Builds</c> settings (spec 0082, "Configuration required").</summary>
internal sealed class SiteBuildOptions
{
    /// <summary>Queued and building Next.js deployments per project: 1 to 100, default 3.</summary>
    public int MaxActivePerProject { get; set; } = 3;

    /// <summary>The inflated bytes of one source upload in MiB: 1 to 4,096, default 256.</summary>
    public int MaxSourceMb { get; set; } = 256;

    /// <summary>Entries of one source upload: 1 to 1,000,000, default 50,000.</summary>
    public int MaxSourceEntries { get; set; } = 50_000;

    /// <summary>A build's memory in MiB: 64 to 4,096, default 2,048.</summary>
    public int MemoryMb { get; set; } = 2048;

    /// <summary>A build's CPUs: 0.1 to 4, default 2.</summary>
    public double Cpus { get; set; } = 2;

    /// <summary>A build's time limit: 1 to 30 minutes, default 15.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How long a build may wait for the sandbox: 1 minute to 24 hours, default 30 minutes.</summary>
    public TimeSpan QueueTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>A build log's bytes: 64 KiB to 50 MiB, default 5 MiB.</summary>
    public long MaxLogBytes { get; set; } = 5 * SiteUploadOptions.Mib;

    /// <summary>Log readers waiting at once per project: 1 to 1,000, default 20.</summary>
    public int MaxLogWaitersPerProject { get; set; } = 20;

    /// <summary>Ready Next.js images kept per site besides its pointers: 1 to 1,000, default 10.</summary>
    public int KeepImages { get; set; } = 10;

    public long MaxSourceBytes => MaxSourceMb * SiteUploadOptions.Mib;
}

/// <summary>The <c>Sites:Ssr</c> settings (spec 0082, "Configuration required").</summary>
internal sealed class SiteSsrOptions
{
    /// <summary>An instance's memory in MiB: 64 to 2,048, default 512.</summary>
    public int MemoryMb { get; set; } = 512;

    /// <summary>An instance's CPUs: 0.1 to 2, default 1.</summary>
    public double Cpus { get; set; } = 1;

    /// <summary>Instances per deployment address: 1 to 10, default 3.</summary>
    public int Instances { get; set; } = 3;

    /// <summary>Requests one instance serves at once: 1 to 256, default 32.</summary>
    public int RequestsPerInstance { get; set; } = 32;

    /// <summary>Seconds until the answer's head: 1 to 300, default 30.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Seconds a whole answer may take: <see cref="TimeoutSeconds"/> to 3,600, default 300.</summary>
    public int MaxDurationSeconds { get; set; } = 300;

    /// <summary>A request body's MiB: 1 to 100, default 10.</summary>
    public int MaxRequestBodyMb { get; set; } = 10;

    /// <summary>Forwarded requests of one client address at once on this process: 1 to 10,000, default 20.</summary>
    public int MaxConcurrentPerAddress { get; set; } = 20;

    /// <summary>The Orvano API origin an instance reads as <c>ORVANO_API_URL</c>; empty sets none. Default <c>http://orvano.internal</c>.</summary>
    public string? ApiUrl { get; set; } = "http://orvano.internal";

    public long MaxRequestBodyBytes => MaxRequestBodyMb * SiteUploadOptions.Mib;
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

    /// <summary>The JSON body of <c>site.deploy</c>, the deploy from inline files, in MiB: 1 to 32, default 5 (spec 0090).</summary>
    public int MaxInlineMb { get; set; } = 5;

    public long MaxUploadBytes => MaxUploadMb * Mib;

    public long MaxInlineBytes => MaxInlineMb * Mib;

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
            else if (ConsoleHost.ConsoleNameOf(publicUrl.Value) is { } console && sites!.Overlaps(console))
            {
                errors.Add($"The setting Sites:BaseUrl must not share a host name with {PublicUrlOptions.ConsoleSetting}: the console's host may not equal the sites host or lie under it (ORVANO_CONSOLE_DOMAIN and ORVANO_SITES_DOMAIN in Compose).");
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
        Range(errors, "Sites:Uploads:MaxInlineMb", uploads.MaxInlineMb, 1, 32);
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
        var builds = options.Builds;
        Range(errors, "Sites:Builds:MaxActivePerProject", builds.MaxActivePerProject, 1, 100);
        Range(errors, "Sites:Builds:MaxSourceMb", builds.MaxSourceMb, 1, 4_096);
        Range(errors, "Sites:Builds:MaxSourceEntries", builds.MaxSourceEntries, 1, 1_000_000);
        Range(errors, "Sites:Builds:MemoryMb", builds.MemoryMb, 64, 4_096);
        if (builds.Cpus is < 0.1 or > 4)
        {
            errors.Add("The setting Sites:Builds:Cpus must be between 0.1 and 4.");
        }

        Span(errors, "Sites:Builds:Timeout", builds.Timeout, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));
        Span(errors, "Sites:Builds:QueueTimeout", builds.QueueTimeout, TimeSpan.FromMinutes(1), TimeSpan.FromHours(24));
        Range(errors, "Sites:Builds:MaxLogBytes", builds.MaxLogBytes, 64 * 1024, 50 * SiteUploadOptions.Mib);
        Range(errors, "Sites:Builds:MaxLogWaitersPerProject", builds.MaxLogWaitersPerProject, 1, 1_000);
        Range(errors, "Sites:Builds:KeepImages", builds.KeepImages, 1, 1_000);
        var ssr = options.Ssr;
        Range(errors, "Sites:Ssr:MemoryMb", ssr.MemoryMb, 64, 2_048);
        if (ssr.Cpus is < 0.1 or > 2)
        {
            errors.Add("The setting Sites:Ssr:Cpus must be between 0.1 and 2.");
        }

        Range(errors, "Sites:Ssr:Instances", ssr.Instances, 1, 10);
        Range(errors, "Sites:Ssr:RequestsPerInstance", ssr.RequestsPerInstance, 1, 256);
        Range(errors, "Sites:Ssr:TimeoutSeconds", ssr.TimeoutSeconds, 1, 300);
        Range(errors, "Sites:Ssr:MaxDurationSeconds", ssr.MaxDurationSeconds, ssr.TimeoutSeconds, 3_600);
        Range(errors, "Sites:Ssr:MaxRequestBodyMb", ssr.MaxRequestBodyMb, 1, 100);
        Range(errors, "Sites:Ssr:MaxConcurrentPerAddress", ssr.MaxConcurrentPerAddress, 1, 10_000);
        if (!string.IsNullOrEmpty(ssr.ApiUrl)
            && (!Uri.TryCreate(ssr.ApiUrl, UriKind.Absolute, out var apiUrl) || apiUrl.Scheme is not ("http" or "https") || apiUrl.PathAndQuery != "/"
                || apiUrl.UserInfo.Length > 0 || ssr.ApiUrl.EndsWith('/')))
        {
            errors.Add("The setting Sites:Ssr:ApiUrl must be empty or an http or https origin such as http://orvano.internal, with no path.");
        }

        ValidateDomains(errors, options.Domains);
        var github = options.GitHub;
        Range(errors, "Sites:GitHub:MaxArchiveMb", github.MaxArchiveMb, 1, 1_024);
        Range(errors, "Sites:GitHub:MaxArchiveInflatedMb", github.MaxArchiveInflatedMb, Math.Max(options.Uploads.MaxSiteMb, builds.MaxSourceMb), 8_192);
        Range(errors, "Sites:GitHub:MaxArchiveEntries", github.MaxArchiveEntries, 1_000, 1_000_000);
        Range(errors, "Sites:GitHub:MaxLinksPerPush", github.MaxLinksPerPush, 1, 10_000);
        Range(errors, "Sites:GitHub:MaxAliasesPerSite", github.MaxAliasesPerSite, 1, 1_000);
        Span(errors, "Sites:GitHub:PreviewRetention", github.PreviewRetention, TimeSpan.FromDays(1), TimeSpan.FromDays(90));
        Span(errors, "Sites:GitHub:IdleAliasRetention", github.IdleAliasRetention, github.PreviewRetention, TimeSpan.FromDays(365));
        Range(errors, "Sites:GitHub:PrunePerRun", github.PrunePerRun, 10, 100_000);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void Span(List<string> errors, string setting, TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value < min || value > max)
        {
            errors.Add($"The setting {setting} must be between {min} and {max}.");
        }
    }

    private static void ValidateDomains(List<string> errors, SiteDomainOptions domains)
    {
        Range(errors, "Sites:Domains:MaxPerProject", domains.MaxPerProject, 1, 1_000);
        Range(errors, "Sites:Domains:RefreshSeconds", domains.RefreshSeconds, 1, 60);
        Range(errors, "Sites:Domains:MaxRoutes", domains.MaxRoutes, 100, 10_000_000);
        Range(errors, "Sites:Domains:VerifyCooldownSeconds", domains.VerifyCooldownSeconds, 0, 3_600);
        Range(errors, "Sites:Domains:VerifiesPerMinute", domains.VerifiesPerMinute, 1, 10_000);
        Range(errors, "Sites:Domains:PendingCheckMinutes", domains.PendingCheckMinutes, 5, 1_440);
        Range(errors, "Sites:Domains:PendingCheckHours", domains.PendingCheckHours, 1, 720);
        Range(errors, "Sites:Domains:RecheckHours", domains.RecheckHours, 1, 168);
        Range(errors, "Sites:Domains:GraceHours", domains.GraceHours, 1, 720);
        Range(errors, "Sites:Domains:ChecksPerRun", domains.ChecksPerRun, 1, 10_000);
        Range(errors, "Sites:Domains:Dns:TimeoutMs", domains.Dns.TimeoutMs, 200, 30_000);
        Range(errors, "Sites:Domains:Dns:MaxConcurrent", domains.Dns.MaxConcurrent, 1, 256);
        if (!string.IsNullOrWhiteSpace(domains.RoutingTarget) && !Domains.DomainNames.TryNormalize(domains.RoutingTarget, true, out _, out var reason))
        {
            errors.Add($"The setting Sites:Domains:RoutingTarget must be empty or a host name: {reason}");
        }

        if (!Domains.DomainRouting.TryParseAddresses(domains.RoutingAddresses, out _, out var bad))
        {
            errors.Add($"The setting Sites:Domains:RoutingAddresses (ORVANO_DOMAIN_ROUTING_ADDRESSES in Compose) must be comma separated IP addresses; '{bad}' is not one.");
        }

        if (!Domains.DnsServers.TryParse(domains.Dns.Servers, out _, out var server))
        {
            errors.Add($"The setting Sites:Domains:Dns:Servers (ORVANO_DOMAIN_DNS_SERVERS in Compose) must be comma separated address[:port] or name[:port] entries; '{server}' is not one.");
        }
    }

    private static void Range(List<string> errors, string setting, long value, long min, long max)
    {
        if (value < min || value > max)
        {
            errors.Add($"The setting {setting} must be between {min} and {max}.");
        }
    }
}
