using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.EmailLinks;

/// <summary>Why a <c>redirect_url</c> was refused: a field error code and its reason.</summary>
internal sealed record LinkRefusal(string Code, string Reason);

/// <summary>
/// The link an email carries back to the app (spec 0018, AC-8): the app's <c>redirect_url</c>, checked against the
/// project's <c>web</c> platforms, with <c>orvano_token</c> and <c>orvano_action</c> set in its query and every other
/// part kept. A link over 2,048 characters (the <see cref="IAuthEmails"/> limit) is refused, so queuing never throws.
/// Spec 0025: with <c>allowAppScheme</c> (the OAuth start and callback only) a URL whose scheme is the identifier of one
/// of the project's <c>ios</c> or <c>android</c> platforms passes too; emailed links stay <c>http</c> and <c>https</c>.
/// </summary>
internal static class RedirectLink
{
    /// <summary>The longest <c>redirect_url</c>, and the longest link.</summary>
    public const int MaxLength = 2048;

    public const string TokenParameter = "orvano_token";

    public const string ActionParameter = "orvano_action";

    /// <summary>Spec 0022: the error code a failed Google or Apple sign in sends back instead of a token.</summary>
    public const string ErrorParameter = "orvano_error";

    /// <summary>
    /// Checks <paramref name="raw"/> against the URL rules and the project's <c>web</c> platforms without building a link
    /// (spec 0022: the OAuth start checks the page before the flow exists, and the callback checks it again).
    /// </summary>
    public static bool TryCheck(string? raw, IProjectDirectory projects, ProjectId projectId, [NotNullWhen(true)] out Uri? uri,
        [NotNullWhen(false)] out LinkRefusal? refusal, bool allowAppScheme = false)
    {
        ArgumentNullException.ThrowIfNull(projects);
        if (!TryParse(raw, out uri, out refusal, allowAppScheme))
        {
            return false;
        }

        if (!IsRegistered(uri, projects, projectId, out refusal))
        {
            uri = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Builds the redirect of a failed sign in (spec 0022): <paramref name="raw"/> with <c>orvano_action</c> and
    /// <c>orvano_error</c> set and no token, or answers why not.
    /// </summary>
    public static bool TryBuildError(string? raw, IProjectDirectory projects, ProjectId projectId, string action, string error,
        [NotNullWhen(true)] out string? link, bool allowAppScheme = false)
    {
        link = null;
        if (!TryCheck(raw, projects, projectId, out var uri, out _, allowAppScheme))
        {
            return false;
        }

        link = Compose(uri, [(ActionParameter, action), (ErrorParameter, error)]);
        if (link.Length > MaxLength)
        {
            link = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Checks <paramref name="raw"/> and builds the link for <paramref name="token"/>, or answers why not. The token is
    /// placed in the query only; nothing logs the result.
    /// </summary>
    public static bool TryBuild(string? raw, IProjectDirectory projects, ProjectId projectId, EmailToken token, string action,
        [NotNullWhen(true)] out string? link, [NotNullWhen(false)] out LinkRefusal? refusal, bool allowAppScheme = false)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(token);
        link = null;
        if (!TryParse(raw, out var uri, out refusal, allowAppScheme) || !IsRegistered(uri, projects, projectId, out refusal))
        {
            return false;
        }

        link = Compose(uri, [(TokenParameter, token.Reveal()), (ActionParameter, action)]);
        if (link.Length > MaxLength)
        {
            link = null;
            refusal = TooLong();
            return false;
        }

        return true;
    }

    /// <summary>
    /// The URL rules without the origin check: absolute <c>http</c> or <c>https</c> (or, with
    /// <paramref name="allowAppScheme"/>, any scheme in the form <c>scheme://host</c>), no user info, no trailing dot.
    /// </summary>
    internal static bool TryParse(string? raw, [NotNullWhen(true)] out Uri? uri, [NotNullWhen(false)] out LinkRefusal? refusal,
        bool allowAppScheme = false)
    {
        uri = null;
        refusal = null;
        if (raw is not null && raw.Length > MaxLength)
        {
            refusal = TooLong();
            return false;
        }

        if (string.IsNullOrEmpty(raw) || raw.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\')
            || !Uri.TryCreate(raw, UriKind.Absolute, out var parsed)
            || (!IsWeb(parsed) && !(allowAppScheme && IsAppSchemeForm(raw, parsed)))
            || parsed.UserInfo.Length > 0
            || parsed.Host.Length == 0
            || parsed.Host.EndsWith('.'))
        {
            refusal = new LinkRefusal("invalid_format", allowAppScheme
                ? "Send an absolute http or https URL of your app, or <scheme>://<host> with your app's scheme, with no user name, spaces or backslashes."
                : "Send an absolute http or https URL of your app, with no user name, spaces or backslashes.");
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>The URL's origin as the platform rule compares it: lowercase punycode host, default port left out.</summary>
    internal static string OriginOf(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var host = uri.HostNameType == UriHostNameType.Dns ? uri.IdnHost : uri.Host;
        var origin = $"{uri.Scheme}://{host.ToLowerInvariant()}";
        return uri.IsDefaultPort ? origin : origin + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
    }

    // The AbsoluteUri's parts, with any orvano_token, orvano_action and orvano_error dropped and the new pairs added
    // before the fragment. Every value added is URL safe (a token, an action, an error code).
    private static string Compose(Uri uri, IReadOnlyList<(string Name, string Value)> added)
    {
        var builder = new StringBuilder(uri.GetLeftPart(UriPartial.Path));
        var separator = '?';
        var query = uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Uri.UnescapeDataString(pair.Split('=', 2)[0].Replace('+', ' '));
            if (name is TokenParameter or ActionParameter or ErrorParameter)
            {
                continue;
            }

            builder.Append(separator).Append(pair);
            separator = '&';
        }

        foreach (var (name, value) in added)
        {
            builder.Append(separator).Append(name).Append('=').Append(value);
            separator = '&';
        }

        var fragment = uri.GetComponents(UriComponents.Fragment, UriFormat.UriEscaped);
        if (fragment.Length > 0 || uri.OriginalString.Contains('#', StringComparison.Ordinal))
        {
            builder.Append('#').Append(fragment);
        }

        return builder.ToString();
    }

    private static bool IsWeb(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

    // Spec 0025, AC-5: <scheme>://<host>..., the authority form the redirect is built on. "scheme:/x" and "scheme:x"
    // have no host and fail here or on the host rule below.
    private static bool IsAppSchemeForm(string raw, Uri parsed) =>
        raw.Length > parsed.Scheme.Length + 3
        && string.CompareOrdinal(raw, parsed.Scheme.Length, "://", 0, 3) == 0
        && parsed.HostNameType != UriHostNameType.Unknown;

    private static bool IsRegistered(Uri uri, IProjectDirectory projects, ProjectId projectId, [NotNullWhen(false)] out LinkRefusal? refusal)
    {
        refusal = null;
        if (IsWeb(uri))
        {
            if (projects.IsRegisteredWebOrigin(projectId, OriginOf(uri)))
            {
                return true;
            }

            refusal = NotRegistered();
            return false;
        }

        if (projects.IsRegisteredAppScheme(projectId, uri.Scheme))
        {
            return true;
        }

        refusal = AppSchemeNotRegistered();
        return false;
    }

    private static LinkRefusal AppSchemeNotRegistered() =>
        new("origin_not_registered",
            "The URL's scheme is not the identifier of one of the project's ios or android platforms. Register an ios or android platform whose identifier is the scheme; a new platform reaches other instances within Projects:OriginsRefreshInterval.");

    private static LinkRefusal NotRegistered() =>
        new("origin_not_registered",
            "The URL's origin is not one of the project's web platforms. Add a web platform for that origin; a new platform reaches other instances within Projects:OriginsRefreshInterval.");

    private static LinkRefusal TooLong() =>
        new("too_long", $"The link to the app may be at most {MaxLength} characters, with the token added. Send a shorter URL.");
}
