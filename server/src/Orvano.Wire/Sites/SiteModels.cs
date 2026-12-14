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
/// <param name="FileCount">How many files it holds.</param>
/// <param name="TotalBytes">The bytes of all its files.</param>
/// <param name="Fallback">The file it serves, with status 200, for a route with no file and no extension (an SPA), or null.</param>
/// <param name="CreatedBy">Who uploaded it.</param>
/// <param name="CreatedAt">When it was made.</param>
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
    DateTimeOffset CreatedAt);
