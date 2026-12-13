using System.Net;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;

namespace Orvano.Modules.GitHub;

/// <summary>The <c>GitHub</c> settings (spec 0066, "Configuration required"), validated at startup.</summary>
internal sealed class GitHubOptions
{
    public const string Section = "GitHub";

    /// <summary>GitHub's API. <c>https</c> unless <see cref="AllowLocal"/>.</summary>
    public string ApiUrl { get; set; } = "https://api.github.com";

    /// <summary>Where the manifest form posts and install links point. <c>https</c> unless <see cref="AllowLocal"/>.</summary>
    public string WebUrl { get; set; } = "https://github.com";

    /// <summary>The only host (with an optional <c>:port</c>) an archive may redirect to.</summary>
    public string CodeloadHost { get; set; } = "codeload.github.com";

    /// <summary>
    /// Only with a loopback <c>Api:PublicUrl</c>: lifts the outbound ranges, allows <c>http</c> and skips the
    /// <c>unreachable</c> refusal, for tests and a developer's machine.
    /// </summary>
    public bool AllowLocal { get; set; }

    /// <summary>The largest delivery body in KiB: 64 to 25,600, default 5,120.</summary>
    public int MaxWebhookKb { get; set; } = 5_120;

    /// <summary>Webhook requests a minute from one address: 10 to 10,000, default 600.</summary>
    public int WebhookRateLimit { get; set; } = 600;

    /// <summary>Callback requests a minute from one address: 5 to 1,000, default 30.</summary>
    public int CallbackRateLimit { get; set; } = 30;

    /// <summary>A push older than this is stale: 1 hour to 7 days, default 3 days.</summary>
    public TimeSpan MaxPushAge { get; set; } = TimeSpan.FromDays(3);

    /// <summary>How long delivery IDs are kept: at least <see cref="MaxPushAge"/> plus a day, at most 30 days, default 7 days.</summary>
    public TimeSpan DeliveryRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>One API call: 5 seconds to 2 minutes, default 30 seconds.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>One archive download: 1 to 30 minutes, default 10 minutes.</summary>
    public TimeSpan ArchiveTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The largest delivery body in bytes.</summary>
    public long MaxWebhookBytes => MaxWebhookKb * 1024L;

    /// <summary><see cref="ApiUrl"/> without a trailing slash.</summary>
    public string ApiBase => ApiUrl.TrimEnd('/');

    /// <summary><see cref="WebUrl"/> without a trailing slash.</summary>
    public string WebBase => WebUrl.TrimEnd('/');
}

/// <summary>Checks the <c>GitHub</c> settings; each error names its setting.</summary>
internal sealed class GitHubOptionsValidator(IOptions<PublicUrlOptions> publicUrl) : IValidateOptions<GitHubOptions>
{
    public ValidateOptionsResult Validate(string? name, GitHubOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        CheckUrl(errors, "ApiUrl", options.ApiUrl, options.AllowLocal);
        CheckUrl(errors, "WebUrl", options.WebUrl, options.AllowLocal);
        if (!CodeloadTarget.TryParse(options.CodeloadHost, out _))
        {
            errors.Add("The setting GitHub:CodeloadHost must be a host name with an optional :port, such as codeload.github.com.");
        }

        if (options.AllowLocal && !IsLoopbackPublicUrl(publicUrl.Value.PublicUrl))
        {
            errors.Add("The setting GitHub:AllowLocal may be true only when Api:PublicUrl is a loopback address, such as http://localhost:8080.");
        }

        if (options.MaxWebhookKb is < 64 or > 25_600)
        {
            errors.Add("The setting GitHub:MaxWebhookKb must be between 64 and 25600.");
        }

        if (options.WebhookRateLimit is < 10 or > 10_000)
        {
            errors.Add("The setting GitHub:WebhookRateLimit must be between 10 and 10000.");
        }

        if (options.CallbackRateLimit is < 5 or > 1_000)
        {
            errors.Add("The setting GitHub:CallbackRateLimit must be between 5 and 1000.");
        }

        if (options.MaxPushAge < TimeSpan.FromHours(1) || options.MaxPushAge > TimeSpan.FromDays(7))
        {
            errors.Add("The setting GitHub:MaxPushAge must be between 01:00:00 and 7.00:00:00.");
        }

        if (options.DeliveryRetention < options.MaxPushAge + TimeSpan.FromDays(1) || options.DeliveryRetention > TimeSpan.FromDays(30))
        {
            errors.Add("The setting GitHub:DeliveryRetention must be at least GitHub:MaxPushAge plus 1 day and at most 30.00:00:00.");
        }

        if (options.RequestTimeout < TimeSpan.FromSeconds(5) || options.RequestTimeout > TimeSpan.FromMinutes(2))
        {
            errors.Add("The setting GitHub:RequestTimeout must be between 00:00:05 and 00:02:00.");
        }

        if (options.ArchiveTimeout < TimeSpan.FromMinutes(1) || options.ArchiveTimeout > TimeSpan.FromMinutes(30))
        {
            errors.Add("The setting GitHub:ArchiveTimeout must be between 00:01:00 and 00:30:00.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void CheckUrl(List<string> errors, string setting, string? value, bool allowLocal)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
            || !(url.Scheme == Uri.UriSchemeHttps || (allowLocal && url.Scheme == Uri.UriSchemeHttp))
            || !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment)
            || url.AbsolutePath.TrimEnd('/').Length > 0)
        {
            errors.Add($"The setting GitHub:{setting} must be an absolute https URL with no path, query or user info{(allowLocal ? " (http is allowed with GitHub:AllowLocal)" : "")}.");
        }
    }

    /// <summary>Whether <paramref name="publicUrl"/> is a URL whose host is <c>localhost</c> or a loopback address.</summary>
    public static bool IsLoopbackPublicUrl(string? publicUrl) =>
        PublicUrl.TryNormalize(publicUrl, out var origin, out _)
        && Uri.TryCreate(origin, UriKind.Absolute, out var url)
        && (url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(url.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address)));
}

/// <summary>The host and port an archive redirect must name exactly (AC-11).</summary>
/// <param name="Host">The host, lowercase.</param>
/// <param name="Port">The port, or null for the scheme's default.</param>
internal sealed record CodeloadTarget(string Host, int? Port)
{
    public static bool TryParse(string? text, out CodeloadTarget target)
    {
        target = new CodeloadTarget("", null);
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate("https://" + text.Trim(), UriKind.Absolute, out var url)
            || url.AbsolutePath != "/" || !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || url.Host.Length == 0)
        {
            return false;
        }

        target = new CodeloadTarget(url.Host.ToLowerInvariant(), text.Contains(':', StringComparison.Ordinal) && !url.IsDefaultPort ? url.Port : null);
        return true;
    }

    /// <summary>Whether <paramref name="location"/> names exactly this host and port, over https (or http with <paramref name="allowHttp"/>), with no user info.</summary>
    public bool Matches(Uri location, bool allowHttp)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (!location.IsAbsoluteUri || !string.IsNullOrEmpty(location.UserInfo)
            || !(location.Scheme == Uri.UriSchemeHttps || (allowHttp && location.Scheme == Uri.UriSchemeHttp))
            || !location.Host.Equals(Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Port is { } port ? location.Port == port : location.Scheme == Uri.UriSchemeHttps && location.Port == 443;
    }
}
