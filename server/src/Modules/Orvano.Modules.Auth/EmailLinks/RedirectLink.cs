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
/// </summary>
internal static class RedirectLink
{
    /// <summary>The longest <c>redirect_url</c>, and the longest link.</summary>
    public const int MaxLength = 2048;

    public const string TokenParameter = "orvano_token";

    public const string ActionParameter = "orvano_action";

    /// <summary>
    /// Checks <paramref name="raw"/> and builds the link for <paramref name="token"/>, or answers why not. The token is
    /// placed in the query only; nothing logs the result.
    /// </summary>
    public static bool TryBuild(string? raw, IProjectDirectory projects, ProjectId projectId, EmailToken token, string action,
        [NotNullWhen(true)] out string? link, [NotNullWhen(false)] out LinkRefusal? refusal)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(token);
        link = null;
        if (!TryParse(raw, out var uri, out refusal))
        {
            return false;
        }

        if (!projects.IsRegisteredWebOrigin(projectId, OriginOf(uri)))
        {
            refusal = new LinkRefusal("origin_not_registered",
                "The URL's origin is not one of the project's web platforms. Add a web platform for that origin; a new platform reaches other instances within Projects:OriginsRefreshInterval.");
            return false;
        }

        link = Compose(uri, token.Reveal(), action);
        if (link.Length > MaxLength)
        {
            link = null;
            refusal = TooLong();
            return false;
        }

        return true;
    }

    /// <summary>The URL rules without the origin check: absolute <c>http</c> or <c>https</c>, no user info, no trailing dot.</summary>
    internal static bool TryParse(string? raw, [NotNullWhen(true)] out Uri? uri, [NotNullWhen(false)] out LinkRefusal? refusal)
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
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || parsed.UserInfo.Length > 0
            || parsed.Host.Length == 0
            || parsed.Host.EndsWith('.'))
        {
            refusal = new LinkRefusal("invalid_format", "Send an absolute http or https URL of your app, with no user name, spaces or backslashes.");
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

    // The AbsoluteUri's parts, with any orvano_token and orvano_action dropped and the new pair added before the fragment.
    private static string Compose(Uri uri, string token, string action)
    {
        var builder = new StringBuilder(uri.GetLeftPart(UriPartial.Path));
        var separator = '?';
        var query = uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Uri.UnescapeDataString(pair.Split('=', 2)[0].Replace('+', ' '));
            if (name is TokenParameter or ActionParameter)
            {
                continue;
            }

            builder.Append(separator).Append(pair);
            separator = '&';
        }

        builder.Append(separator).Append(TokenParameter).Append('=').Append(token)
            .Append('&').Append(ActionParameter).Append('=').Append(action);
        var fragment = uri.GetComponents(UriComponents.Fragment, UriFormat.UriEscaped);
        if (fragment.Length > 0 || uri.OriginalString.Contains('#', StringComparison.Ordinal))
        {
            builder.Append('#').Append(fragment);
        }

        return builder.ToString();
    }

    private static LinkRefusal TooLong() =>
        new("too_long", $"The link to the app may be at most {MaxLength} characters, with the token added. Send a shorter URL.");
}
