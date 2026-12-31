using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Api;

/// <summary>Which of the instance's hosts a request came to (spec 0105, "The host of a request").</summary>
public enum HostKind
{
    /// <summary>No console address is set: the one host serves everything.</summary>
    Shared,

    /// <summary>The API host: everything but the console and signing in to it. Also any host Orvano does not know.</summary>
    Api,

    /// <summary>The console host: the console and what it needs, nothing else.</summary>
    Console,

    /// <summary>
    /// Plain HTTP to exactly <c>localhost</c> or a loopback IP address, from inside the server: serves everything, as if
    /// there were no console address. <c>orvano server init</c> claims the server this way (AC-6).
    /// </summary>
    Local,
}

/// <summary>
/// Tells the console host from the API host by the <c>Host</c> header's name (spec 0105). Never reads
/// <c>X-Forwarded-Host</c>. Ports do not count, as they do not for cookies.
/// </summary>
public sealed class ConsoleHost(IOptions<PublicUrlOptions> options)
{
    private readonly Lazy<HostNames?> _names = new(() => Names(options.Value));

    /// <summary>Whether the console has an address of its own.</summary>
    public bool IsSplit => _names.Value is not null;

    /// <summary>The host <paramref name="context"/>'s request came to.</summary>
    public HostKind Of(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_names.Value is not { } names)
        {
            return HostKind.Shared;
        }

        // The header as sent: Request.Host turns an international name's punycode into Unicode, and the settings hold punycode.
        var host = Trim(new HostString(context.Request.Headers.Host.ToString()).Host);

        // Caddy forwards with https, so plain http to a loopback name comes from inside the server, unless that is the
        // very address (name and scheme) of the API or the console.
        var plain = !context.Request.IsHttps;
        var sameScheme = names.IsHttp == plain;
        if (string.Equals(host, names.Console, StringComparison.OrdinalIgnoreCase) && (sameScheme || !IsLoopback(host)))
        {
            return HostKind.Console;
        }

        var isApi = sameScheme && string.Equals(host, names.Api, StringComparison.OrdinalIgnoreCase);
        return plain && !isApi && IsLoopback(host) ? HostKind.Local : HostKind.Api;
    }

    /// <summary>A URL's host name as this class compares it: ASCII, lowercase, no last dot, no brackets.</summary>
    internal static string NameOf(Uri url) => Trim(url.IdnHost).ToLowerInvariant();

    /// <summary>The console host's name, or null when there is none or the setting is not valid.</summary>
    public static string? ConsoleNameOf(PublicUrlOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return !string.IsNullOrWhiteSpace(options.ConsoleUrl) && PublicUrl.TryNormalize(options.ConsoleUrl, out var origin, out _) ? NameOf(new Uri(origin)) : null;
    }

    private static HostNames? Names(PublicUrlOptions options)
    {
        if (ConsoleNameOf(options) is not { } console || !PublicUrl.TryNormalize(options.PublicUrl, out var origin, out _))
        {
            return null;
        }

        var api = new Uri(origin);
        return new HostNames(NameOf(api), api.Scheme == Uri.UriSchemeHttp, console);
    }

    private static string Trim(string host) => host.Trim('[', ']').TrimEnd('.');

    private static bool IsLoopback(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));

    private sealed record HostNames(string Api, bool IsHttp, string Console);
}
