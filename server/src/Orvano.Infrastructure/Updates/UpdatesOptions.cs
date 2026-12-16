using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Updates;

/// <summary>The <c>Updates:</c> settings (spec 0095, AC-1), validated at startup.</summary>
internal sealed class UpdatesOptions
{
    public const string Section = "Updates";

    /// <summary>GitHub's release list for Orvano, the default feed.</summary>
    public const string DefaultFeedUrl = "https://api.github.com/repos/orvanohq/orvano/releases?per_page=100";

    /// <summary>Whether the server checks for new releases (Compose <c>ORVANO_UPDATE_CHECK</c>). Default <c>true</c>.</summary>
    public bool CheckEnabled { get; set; } = true;

    /// <summary>The release feed (Compose <c>ORVANO_UPDATE_FEED_URL</c>); empty keeps the default.</summary>
    public string? FeedUrl { get; set; }

    /// <summary>Whether an <c>http</c> feed is allowed, for a test or a mirror on a private network. Default <c>false</c>.</summary>
    public bool AllowHttp { get; set; }

    /// <summary>How often the check runs: 1 hour to 7 days, default 24 hours.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The feed to read.</summary>
    public Uri Feed => new(string.IsNullOrWhiteSpace(FeedUrl) ? DefaultFeedUrl : FeedUrl, UriKind.Absolute);
}

internal sealed class UpdatesOptionsValidator : IValidateOptions<UpdatesOptions>
{
    public ValidateOptionsResult Validate(string? name, UpdatesOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(options.FeedUrl))
        {
            if (!Uri.TryCreate(options.FeedUrl, UriKind.Absolute, out var feed) || !(feed.Scheme == Uri.UriSchemeHttps || (feed.Scheme == Uri.UriSchemeHttp && options.AllowHttp))
                || !string.IsNullOrEmpty(feed.UserInfo) || !string.IsNullOrEmpty(feed.Fragment))
            {
                errors.Add("The setting Updates:FeedUrl must be an absolute https URL without user info (http only with Updates:AllowHttp true).");
            }
        }

        if (options.Interval < TimeSpan.FromHours(1) || options.Interval > TimeSpan.FromDays(7))
        {
            errors.Add("The setting Updates:Interval must be between 01:00:00 (1 hour) and 7.00:00:00 (7 days).");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
