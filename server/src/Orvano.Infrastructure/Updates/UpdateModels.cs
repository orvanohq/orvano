using Orvano.Wire.Versions;

namespace Orvano.Infrastructure.Updates;

/// <summary>The answer of <c>update.get_status</c> (spec 0095, AC-3).</summary>
/// <param name="CurrentVersion">The version this server runs, such as 0.4.0.</param>
/// <param name="Check">on or off (Updates:CheckEnabled, Compose ORVANO_UPDATE_CHECK).</param>
/// <param name="Status">up_to_date, update_available or unknown.</param>
/// <param name="Reason">
/// Null, or for unknown: check_off, not_a_release (a development build), not_checked_yet, check_failed (no good check
/// yet) or stale (the last good check is older than 7 days).
/// </param>
/// <param name="CheckedAt">When the last good check finished, or null.</param>
/// <param name="LastError">
/// Null, or why the last check failed: unreachable, rate_limited, not_found or bad_answer. Set even while the status
/// comes from an older good check.
/// </param>
/// <param name="Latest">The newest release this server may move to, or null.</param>
/// <param name="UpgradeCommands">When an update is available, the two commands that install the new CLI and upgrade; otherwise empty.</param>
internal sealed record UpdateStatusReport(
    string CurrentVersion,
    string Check,
    string Status,
    string? Reason,
    DateTimeOffset? CheckedAt,
    string? LastError,
    UpdateRelease? Latest,
    IReadOnlyList<string> UpgradeCommands);

/// <summary>A release.</summary>
/// <param name="Version">The version, such as 0.5.0.</param>
/// <param name="PublishedAt">When it was published, or null when the feed does not say.</param>
/// <param name="Prerelease">Whether it is a prerelease, such as 0.5.0-beta.1.</param>
/// <param name="ReleaseUrl">Its release notes on GitHub.</param>
internal sealed record UpdateRelease(string Version, DateTimeOffset? PublishedAt, bool Prerelease, string ReleaseUrl)
{
    public static UpdateRelease Of(ReleaseVersion version, DateTimeOffset? publishedAt) =>
        new(version.ToString(), publishedAt, version.IsPrerelease, $"https://github.com/orvanohq/orvano/releases/tag/v{version}");
}

/// <summary>The wire values of <see cref="UpdateStatusReport"/>.</summary>
internal static class UpdateValues
{
    public const string On = "on";
    public const string Off = "off";
    public const string UpToDate = "up_to_date";
    public const string UpdateAvailable = "update_available";
    public const string Unknown = "unknown";

    public const string CheckOff = "check_off";
    public const string NotARelease = "not_a_release";
    public const string NotCheckedYet = "not_checked_yet";
    public const string CheckFailed = "check_failed";
    public const string Stale = "stale";

    public const string Unreachable = "unreachable";
    public const string RateLimited = "rate_limited";
    public const string NotFound = "not_found";
    public const string BadAnswer = "bad_answer";
}
