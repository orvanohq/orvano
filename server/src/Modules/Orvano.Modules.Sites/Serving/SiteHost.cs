using System.Diagnostics.CodeAnalysis;
using System.Net;
using Orvano.Modules.Sites.GitHub;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Serving;

/// <summary>
/// The parsed <c>Sites:BaseUrl</c> (spec 0076, AC-6): its scheme, host and port, the addresses of a site and a deployment,
/// and the parse of a request host into a site label.
/// </summary>
internal sealed class SitesBase
{
    private SitesBase(string scheme, string host, int? port)
    {
        Scheme = scheme;
        Host = host;
        Port = port;
    }

    /// <summary><c>http</c> or <c>https</c>.</summary>
    public string Scheme { get; }

    /// <summary>The sites host in lowercase ASCII, such as <c>sites.example.com</c>.</summary>
    public string Host { get; }

    /// <summary>The port when the base URL names one, else null.</summary>
    public int? Port { get; }

    /// <summary>
    /// Parses <paramref name="value"/>: an origin, <c>https</c>, or <c>http</c> only for <c>localhost</c>, a host under
    /// <c>.localhost</c> or a loopback address; no path, query, fragment or user info; a host name of at least two labels.
    /// The scheme's default port and the host's trailing dot are accepted and dropped.
    /// </summary>
    public static bool TryParse(string? value, [NotNullWhen(true)] out SitesBase? sites, [NotNullWhen(false)] out string? reason)
    {
        sites = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            reason = "must be an http or https origin, such as https://sites.example.com.";
            return false;
        }

        // The URI drops a port that is its scheme's own (:443 on https), so it is taken off the text too before the two are compared.
        var typed = value!.TrimEnd('/');
        var port = uri.IsDefaultPort ? $":{uri.Port}" : "";
        if (port.Length > 0 && typed.EndsWith(port, StringComparison.Ordinal))
        {
            typed = typed[..^port.Length];
        }

        if (uri.AbsolutePath is not ("/" or "") || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0
            || typed.Length != uri.GetLeftPart(UriPartial.Authority).Length)
        {
            reason = "must be an origin with no path, query, fragment or user info, such as https://sites.example.com.";
            return false;
        }

        // A request's host is matched without its trailing dot, so the sites host is kept without one.
        var host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        if (uri.HostNameType != UriHostNameType.Dns || !host.Contains('.', StringComparison.Ordinal))
        {
            reason = "must name a host of at least two labels, such as sites.example.com (a wildcard DNS record *.sites.example.com points at Orvano).";
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !IsLocal(host))
        {
            reason = "must use https, except on localhost or a host under .localhost.";
            return false;
        }

        sites = new SitesBase(uri.Scheme, host, uri.IsDefaultPort ? null : uri.Port);
        reason = null;
        return true;
    }

    /// <summary>Whether the sites host is local (<c>localhost</c> or under <c>.localhost</c>), where Caddy is its own authority.</summary>
    public bool IsLocalHost => IsLocal(Host);

    /// <summary>Whether <paramref name="otherHost"/> equals the sites host or lies under it.</summary>
    public bool Overlaps(string otherHost)
    {
        var other = otherHost.TrimEnd('.').ToLowerInvariant();
        return other == Host || other.EndsWith("." + Host, StringComparison.Ordinal);
    }

    /// <summary>The production address of a site.</summary>
    public string SiteUrl(string name) => Url(name);

    /// <summary>The preview address of a deployment.</summary>
    public string DeploymentUrl(string name, SiteDeploymentId deployment) => Url(SiteLabel.PreviewLabel(name, deployment));

    /// <summary>The address of an alias of a site (spec 0087, AC-15).</summary>
    public string AliasUrl(string name, string alias) => Url(SiteLabel.AliasLabel(name, alias));

    /// <summary>
    /// The site label of a request's <c>Host</c> header (port and a trailing dot ignored, without case), or null when the
    /// host is not exactly one label below the sites host or the label is not a site address.
    /// </summary>
    public SiteLabel? Match(string? hostHeader)
    {
        if (string.IsNullOrEmpty(hostHeader) || hostHeader.Length > 300)
        {
            return null;
        }

        var host = hostHeader;
        if (host.StartsWith('['))
        {
            return null;
        }

        var colon = host.LastIndexOf(':');
        if (colon >= 0)
        {
            host = host[..colon];
        }

        host = host.TrimEnd('.');
        if (host.Length <= Host.Length + 1 || !host.EndsWith(Host, StringComparison.OrdinalIgnoreCase) || host[host.Length - Host.Length - 1] != '.')
        {
            return null;
        }

        var label = host[..(host.Length - Host.Length - 1)];
        foreach (var c in label)
        {
            if (c > 127)
            {
                return null;
            }
        }

        return SiteLabel.Parse(label.ToLowerInvariant());
    }

    private string Url(string label) => Port is { } port ? $"{Scheme}://{label}.{Host}:{port}" : $"{Scheme}://{label}.{Host}";

    private static bool IsLocal(string host) =>
        host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
}

/// <summary>
/// A site address's one label (spec 0076, AC-6; spec 0087, AC-15): <c>&lt;name&gt;</c> for production,
/// <c>&lt;id&gt;--&lt;name&gt;</c> for a deployment's preview, <c>&lt;alias&gt;--&lt;name&gt;</c> for a branch or pull
/// request alias.
/// </summary>
/// <param name="Name">The site's name.</param>
/// <param name="Deployment">The previewed deployment, or null.</param>
/// <param name="Alias">The alias part of an alias label, or null.</param>
internal sealed record SiteLabel(string Name, SiteDeploymentId? Deployment, string? Alias = null)
{
    /// <summary>The label of a deployment's preview address: its ID without <c>sdp_</c>, two hyphens, the site's name.</summary>
    public static string PreviewLabel(string name, SiteDeploymentId deployment) => deployment.ToString()[4..] + "--" + name;

    /// <summary>The label of an alias address.</summary>
    public static string AliasLabel(string name, string alias) => alias + "--" + name;

    /// <summary>Whether the label is a preview address: a deployment's or an alias's.</summary>
    public bool IsPreview => Deployment is not null || Alias is not null;

    /// <summary>The label as text.</summary>
    public string Text => Deployment is { } d ? PreviewLabel(Name, d) : Alias is { } a ? AliasLabel(Name, a) : Name;

    /// <summary>Parses a lowercase label, or null when it is none of the three forms.</summary>
    public static SiteLabel? Parse(string label)
    {
        var split = label.IndexOf("--", StringComparison.Ordinal);
        if (split < 0)
        {
            return SiteNames.IsValid(label) ? new SiteLabel(label, null) : null;
        }

        var name = label[(split + 2)..];
        if (!SiteNames.IsValid(name))
        {
            return null;
        }

        var head = label[..split];
        if (SiteDeploymentId.TryParse("sdp_" + head, null, out var deployment))
        {
            return new SiteLabel(name, deployment);
        }

        return AliasLabels.IsValid(head) ? new SiteLabel(name, null, head) : null;
    }
}
