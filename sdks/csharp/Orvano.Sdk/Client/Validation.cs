using System.Globalization;
using System.Text.RegularExpressions;

// AC-5 names the option the caller set, not this method's parameter.
#pragma warning disable CA2208

namespace Orvano.Sdk;

/// <summary>
/// The checks of <see cref="OrvanoServerOptions"/> (spec 0073, AC-5), before any request. Each throws an
/// <see cref="ArgumentException"/> naming the option; no message repeats a key or token.
/// </summary>
internal static partial class Validation
{
    public const int MaxAttemptsLimit = 10;

    /// <summary>The longest wait a .NET timer takes, about 49.7 days.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>The URL without a trailing <c>/</c>: <c>https</c>, or <c>http</c> for a loopback host or when allowed.</summary>
    public static string CheckUrl(Uri? url, bool allowInsecureHttp)
    {
        const string Name = nameof(OrvanoServerOptions.Url);
        if (url is null || !url.IsAbsoluteUri || string.IsNullOrEmpty(url.Host))
        {
            throw new ArgumentException("The Url must be an absolute URL such as https://orvano.example.com.", Name);
        }

        if (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)
        {
            throw new ArgumentException("The Url must use https.", Name);
        }

        if (url.Scheme == Uri.UriSchemeHttp && !allowInsecureHttp && !IsLoopbackHost(url.Host))
        {
            throw new ArgumentException("The Url must use https; plain http is allowed only for a loopback host unless AllowInsecureHttp is true.", Name);
        }

        if (url.UserInfo.Length > 0)
        {
            throw new ArgumentException("The Url must not hold user info.", Name);
        }

        if (url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            throw new ArgumentException("The Url must not have a query or a fragment.", Name);
        }

        if (url.AbsolutePath != "/")
        {
            throw new ArgumentException("The Url must not have a path.", Name);
        }

        return url.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>
    /// Refuses a path one of whose parts is empty, <c>.</c> or <c>..</c>: a URL drops such a part, so the call would reach
    /// another operation than the one its caller named. Generated code escapes every argument, so only these values get here.
    /// </summary>
    public static void CheckPath(string path)
    {
        foreach (var part in path.Split('/').Skip(1))
        {
            if (part is "" or "." or "..")
            {
                throw new ArgumentException("An ID or a name in the path is empty, \".\" or \"..\".");
            }
        }
    }

    /// <summary>
    /// Refuses a header value a caller gave that holds anything but printable ASCII, so the value is exactly one header.
    /// The message never repeats it.
    /// </summary>
    public static void CheckHeader(string name, string value)
    {
        if (value.Any(c => c is < ' ' or > '~'))
        {
            throw new ArgumentException($"The value for the {name} header can hold only printable ASCII characters.");
        }
    }

    /// <summary><c>127.0.0.1</c>, <c>::1</c>, <c>localhost</c> and any <c>*.localhost</c> (spec 0012).</summary>
    public static bool IsLoopbackHost(string host)
    {
        var lower = host.ToLowerInvariant();
        return lower is "127.0.0.1" or "::1" or "[::1]" or "localhost" || lower.EndsWith(".localhost", StringComparison.Ordinal);
    }

    public static string CheckProject(string? project) =>
        project is not null && ProjectPattern().IsMatch(project)
            ? project
            : throw new ArgumentException("The Project must be a project ID such as prj_01j....", nameof(OrvanoServerOptions.Project));

    /// <summary>Exactly one credential, each by its shape; the message never repeats the value.</summary>
    public static string CheckCredential(string? apiKey, string? agentToken)
    {
        if ((apiKey is null) == (agentToken is null))
        {
            throw new ArgumentException("Set exactly one of ApiKey and AgentToken.", nameof(OrvanoServerOptions.ApiKey));
        }

        if (agentToken is not null)
        {
            return AgentTokenPattern().IsMatch(agentToken)
                ? agentToken
                : throw new ArgumentException("The AgentToken must be an agent token that starts with ora_.", nameof(OrvanoServerOptions.AgentToken));
        }

        return ApiKeyPattern().IsMatch(apiKey!)
            ? apiKey!
            : throw new ArgumentException("The ApiKey must be a server key that starts with ork_.", nameof(OrvanoServerOptions.ApiKey));
    }

    public static TimeSpan CheckTimeout(TimeSpan timeout) =>
        timeout > TimeSpan.Zero && timeout <= MaxTimeout
            ? timeout
            : throw new ArgumentException("The Timeout must be positive and at most " + MaxTimeout.ToString("c", CultureInfo.InvariantCulture) + " (49.7 days).", nameof(OrvanoServerOptions.Timeout));

    public static int CheckMaxAttempts(int maxAttempts) =>
        maxAttempts is >= 1 and <= MaxAttemptsLimit
            ? maxAttempts
            : throw new ArgumentException("The MaxAttempts must be 1 to 10.", nameof(OrvanoServerOptions.MaxAttempts));

    [GeneratedRegex("^prj_[0-9a-hjkmnp-tv-z]{26}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPattern();

    [GeneratedRegex("^ork_[0-9a-hjkmnp-tv-z]{48}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeyPattern();

    [GeneratedRegex("^ora_[0-9a-hjkmnp-tv-z]{48}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex AgentTokenPattern();
}
