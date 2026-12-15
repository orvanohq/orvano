using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Sites;

// The public deployment shape of spec 0076 (AC-8), shared by orvano and the CLI. The site itself, with its environment
// maps, is the Sites module's own type.

/// <summary>A deployment of a site (spec 0076, AC-8): one upload's files, never changed after it is made.</summary>
/// <param name="Id">The deployment.</param>
/// <param name="SiteId">Its site.</param>
/// <param name="Site">The site's name.</param>
/// <param name="Url">Its own preview address, or null when the instance has no sites domain (Sites:BaseUrl).</param>
/// <param name="Production">Whether the site's production address serves it now.</param>
/// <param name="ArchiveFormat">What was uploaded: <c>zip</c> or <c>tar_gz</c>.</param>
/// <param name="FileCount">How many files it holds (0 for a Next.js deployment, whose files live in its image).</param>
/// <param name="TotalBytes">The bytes of all its files, or of a Next.js deployment's uploaded source.</param>
/// <param name="Fallback">The file it serves, with status 200, for a route with no file and no extension (an SPA), or null.</param>
/// <param name="CreatedBy">Who uploaded it.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="Kind">What it serves (spec 0082): <c>static</c> files or a <c>nextjs</c> server. It never changes.</param>
/// <param name="Status">
/// <c>ready</c> (a static deployment, unless one from GitHub <c>failed</c> before it held files), or for a Next.js build
/// <c>queued</c>, <c>building</c>, <c>failed</c> or <c>expired</c> (its image was removed; deploy again).
/// </param>
/// <param name="Failure">Why the build failed, or null.</param>
/// <param name="PromoteOnReady">Whether it goes to production when its build is ready.</param>
/// <param name="StartedAt">When its build started, or null.</param>
/// <param name="FinishedAt">When its build ended (or, for a static deployment, when it was made), or null.</param>
/// <param name="LogLines">How many build log lines it holds.</param>
/// <param name="LogTruncated">Whether its build log reached its cap.</param>
/// <param name="Source">Where it came from (spec 0087): <c>upload</c> or <c>github</c>.</param>
/// <param name="Git">Where a deployment from GitHub took its source, or null for an upload.</param>
public sealed record SiteDeployment(
    SiteDeploymentId Id,
    SiteId SiteId,
    string Site,
    string? Url,
    bool Production,
    string ArchiveFormat,
    int FileCount,
    long TotalBytes,
    string? Fallback,
    EventActor CreatedBy,
    DateTimeOffset CreatedAt,
    string Kind,
    string Status,
    SiteDeploymentFailure? Failure,
    bool PromoteOnReady,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    int LogLines,
    bool LogTruncated,
    string Source,
    SiteDeploymentGit? Git);

/// <summary>Why a Next.js build, or a deployment from GitHub (spec 0087), failed (spec 0082, AC-3).</summary>
/// <param name="Reason">
/// <c>exit_code</c>, <c>timeout</c>, <c>out_of_memory</c>, <c>disk_limit</c>, <c>start_failed</c>, <c>source_invalid</c>,
/// <c>source_too_large</c>, <c>source_missing</c>, <c>runtime_unavailable</c>, <c>queue_timeout</c>,
/// <c>executor_unavailable</c>, <c>interrupted</c> or <c>internal</c>; for a deployment from GitHub also
/// <c>source_unavailable</c> (GitHub refused the download for good) and <c>limit_reached</c> (a deployment cap or quota).
/// </param>
/// <param name="ExitCode">The build command's exit code, with <c>exit_code</c> only.</param>
public sealed record SiteDeploymentFailure(string Reason, long? ExitCode);
