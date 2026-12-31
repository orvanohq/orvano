using System.Net;
using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Api;

/// <summary>
/// The required <c>Api:PublicUrl</c> setting (spec 0024, AC-1), the address apps call, and the optional
/// <c>Api:ConsoleUrl</c> (spec 0105), an address of its own for the console. Every link the instance makes starts with
/// one of them. Bound from the <c>Api</c> section, apart from <see cref="ApiOptions"/>, so a host command or the
/// contract export that never builds a link never needs them.
/// </summary>
public sealed class PublicUrlOptions
{
    /// <summary>The setting's full name, for messages.</summary>
    public const string Setting = "Api:PublicUrl";

    /// <summary>The address, such as <c>https://orvano.example.com</c>. Compose passes <c>ORVANO_PUBLIC_URL</c>.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>The console setting's full name, for messages.</summary>
    public const string ConsoleSetting = "Api:ConsoleUrl";

    /// <summary>
    /// The console's own address, such as <c>https://console.example.com</c>, or empty when the console is on
    /// <see cref="PublicUrl"/> (spec 0105). Compose passes <c>ORVANO_CONSOLE_URL</c>, else <c>https://</c> and
    /// <c>ORVANO_CONSOLE_DOMAIN</c>.
    /// </summary>
    public string? ConsoleUrl { get; set; }
}

/// <summary>
/// Checks <c>Api:PublicUrl</c> and <c>Api:ConsoleUrl</c> at startup; the message names the setting, its Compose variable
/// and the rule.
/// </summary>
internal sealed class PublicUrlOptionsValidator : IValidateOptions<PublicUrlOptions>
{
    private const string ConsoleName = $"The setting {PublicUrlOptions.ConsoleSetting} (ORVANO_CONSOLE_URL or ORVANO_CONSOLE_DOMAIN in Compose)";
    private const string PublicName = $"{PublicUrlOptions.Setting} (ORVANO_PUBLIC_URL or ORVANO_DOMAIN in Compose)";

    public ValidateOptionsResult Validate(string? name, PublicUrlOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!PublicUrl.TryNormalize(options.PublicUrl, out var origin, out var reason))
        {
            return ValidateOptionsResult.Fail($"The setting {PublicUrlOptions.Setting} (ORVANO_PUBLIC_URL in Compose) {reason}");
        }

        if (string.IsNullOrWhiteSpace(options.ConsoleUrl))
        {
            return ValidateOptionsResult.Success;
        }

        if (!PublicUrl.TryNormalize(options.ConsoleUrl, out var console, out reason))
        {
            return ValidateOptionsResult.Fail($"{ConsoleName} {reason} Leave it empty to keep the console on {PublicName}.");
        }

        var api = new Uri(origin);
        var own = new Uri(console);
        if (ConsoleHost.NameOf(api) == ConsoleHost.NameOf(own))
        {
            // Cookies ignore ports, so another port of the same name would share the console's session cookie.
            return ValidateOptionsResult.Fail($"{ConsoleName} must have another host name than {PublicName}; another port is not enough. Leave it empty to keep the console on that address.");
        }

        return api.Scheme == own.Scheme
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{ConsoleName} must have the same scheme as {PublicName}: both https, or both http on a loopback host.");
    }
}

/// <summary>
/// The instance's canonical addresses: the API address (spec 0024) and the console address (spec 0105), which are the
/// same unless <c>Api:ConsoleUrl</c> is set. Links are built only here, never from a request's <c>Host</c>: a link a
/// person opens now to work in the console uses <see cref="Console"/>, an address kept outside Orvano (an app, an
/// end user's email, an AI client, GitHub) uses <see cref="Origin"/>, which never changes. Reads the settings when a
/// link is built, so resolving this service never fails.
/// </summary>
public sealed class PublicUrl(IOptions<PublicUrlOptions> options)
{
    /// <summary>The API address as a normalized origin: lowercase scheme and host (punycode), no default port, no trailing slash.</summary>
    public string Origin
    {
        get
        {
            if (!TryNormalize(options.Value.PublicUrl, out var origin, out var reason))
            {
                throw new InvalidOperationException($"The setting {PublicUrlOptions.Setting} {reason}");
            }

            return origin;
        }
    }

    /// <summary>The console address as a normalized origin: <c>Api:ConsoleUrl</c>, else <see cref="Origin"/>.</summary>
    public string ConsoleOrigin
    {
        get
        {
            if (string.IsNullOrWhiteSpace(options.Value.ConsoleUrl))
            {
                return Origin;
            }

            if (!TryNormalize(options.Value.ConsoleUrl, out var origin, out var reason))
            {
                throw new InvalidOperationException($"The setting {PublicUrlOptions.ConsoleSetting} {reason}");
            }

            return origin;
        }
    }

    /// <summary>An absolute link to a console path on the console address, such as <c>/console/invite/#&lt;token&gt;</c>.</summary>
    /// <param name="path">A path starting with <c>/</c>.</param>
    public string Console(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith('/'))
        {
            throw new ArgumentException("The path must start with '/'.", nameof(path));
        }

        return ConsoleOrigin + path;
    }

    /// <summary>
    /// Checks and normalizes a public URL: an absolute <c>https</c> URL, or <c>http</c> on a loopback host; no user
    /// info, query, fragment or path other than <c>/</c>.
    /// </summary>
    /// <param name="value">The configured value.</param>
    /// <param name="origin">The normalized origin.</param>
    /// <param name="reason">Why it was refused, as the end of a sentence that starts with the setting's name.</param>
    public static bool TryNormalize(string? value, out string origin, out string reason)
    {
        origin = "";
        if (string.IsNullOrWhiteSpace(value))
        {
            reason = "is required: set it to the address people open the console at, such as https://orvano.example.com.";
            return false;
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            reason = $"must be an absolute http or https URL, such as https://orvano.example.com, not '{Shorten(value)}'.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            reason = "must not hold a user name or password.";
            return false;
        }

        if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            reason = "must be an origin with no path, query or fragment, such as https://orvano.example.com.";
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !IsLoopback(uri))
        {
            reason = "must use https, except on a loopback host (localhost, *.localhost, 127.0.0.1 or ::1).";
            return false;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        if (host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('['))
        {
            host = $"[{host}]";
        }

        origin = uri.IsDefaultPort ? $"{uri.Scheme}://{host}" : $"{uri.Scheme}://{host}:{uri.Port}";
        reason = "";
        return true;
    }

    /// <summary>Whether <paramref name="value"/> is a valid public URL on a loopback host.</summary>
    /// <param name="value">The configured value.</param>
    public static bool IsLoopback(string? value) =>
        TryNormalize(value, out var origin, out _) && Uri.TryCreate(origin, UriKind.Absolute, out var uri) && IsLoopback(uri);

    private static bool IsLoopback(Uri uri)
    {
        var host = uri.IdnHost.ToLowerInvariant();
        return host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal)
            || (IPAddress.TryParse(uri.DnsSafeHost, out var address) && IPAddress.IsLoopback(address));
    }

    private static string Shorten(string value) => value.Length <= 100 ? value : value[..100] + "…";
}
