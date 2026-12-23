using System.Net;
using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Api;

/// <summary>The optional <c>Api</c> settings (spec 0006, "Configuration required"). Every one has a default.</summary>
public sealed class ApiOptions
{
    public const string Section = "Api";

    internal static readonly string[] DefaultTrustedProxies =
        ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"];

    /// <summary>The docs site that problem <c>docs_url</c> values point at. No trailing slash.</summary>
    public string DocsBaseUrl { get; set; } = "https://orvano.dev";

    /// <summary>The largest JSON body read under <c>/v1</c>, in bytes.</summary>
    public long MaxJsonBodyBytes { get; set; } = 1_048_576;

    /// <summary>
    /// Address ranges allowed to set <c>X-Forwarded-For</c>. Starts empty; the defaults apply only when nothing is
    /// bound, because the configuration binder appends to a list that already has items.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = [];

    /// <summary>
    /// The host names or addresses of the reverse proxies, comma separated (Compose: <c>caddy</c>, spec 0101, AC-14).
    /// When set, a peer at any other address has its <c>X-Forwarded-*</c> headers dropped, even inside
    /// <see cref="TrustedProxies"/>. Empty leaves <see cref="TrustedProxies"/> as the only rule.
    /// </summary>
    public string ProxyHosts { get; set; } = "";

    /// <summary>How many <c>X-Forwarded-For</c> hops to read back.</summary>
    public int ForwardLimit { get; set; } = 1;

    /// <summary>Whether HTTPS responses on a real host name carry <c>Strict-Transport-Security</c>.</summary>
    public bool Hsts { get; set; } = true;

    /// <summary>
    /// Marks a local dev instance made by <c>orvano dev</c> (spec 0059): <c>GET /v1/setup</c> answers it as
    /// <c>local_dev</c> so the console shows a badge. A label only; nothing else in the server reads it.
    /// </summary>
    public bool LocalDev { get; set; }

    public RateLimitOptions RateLimits { get; set; } = new();

    public IdempotencyOptions Idempotency { get; set; } = new();

    /// <summary>The names in <see cref="ProxyHosts"/>.</summary>
    internal IReadOnlyList<string> ProxyHostList => (ProxyHosts ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The trusted proxy list after defaults.</summary>
    internal IReadOnlyList<string> EffectiveTrustedProxies => TrustedProxies.Count == 0 ? DefaultTrustedProxies : TrustedProxies;
}

/// <summary>The <c>Api:RateLimits</c> settings.</summary>
public sealed class RateLimitOptions
{
    public bool Enabled { get; set; } = true;

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Requests per window for a caller with no sign in, counted by address.</summary>
    public int Anonymous { get; set; } = 120;

    /// <summary>Requests per window for a user or an account.</summary>
    public int User { get; set; } = 600;

    /// <summary>Requests per window for an API key, an agent or the system.</summary>
    public int Server { get; set; } = 3000;

    /// <summary>File link requests per window, counted by address apart from the anonymous budget (spec 0043).</summary>
    public int FileUrls { get; set; } = 1200;

    /// <summary>Guest calls on <c>/fn</c> per window, counted by address apart from the anonymous budget (spec 0062, AC-4).</summary>
    public int FunctionGuests { get; set; } = 600;

    /// <summary>Site requests and TLS asks per window, counted by address apart from the anonymous budget (spec 0076, AC-11).</summary>
    public int SiteRequests { get; set; } = 3000;
}

/// <summary>The <c>Api:Idempotency</c> settings.</summary>
public sealed class IdempotencyOptions
{
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(1);

    public TimeSpan ClaimLock { get; set; } = TimeSpan.FromMinutes(1);

    public int MaxStoredBodyBytes { get; set; } = 262_144;

    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>Checks every <c>Api</c> setting at startup; each failure names its setting.</summary>
internal sealed class ApiOptionsValidator : IValidateOptions<ApiOptions>
{
    public ValidateOptionsResult Validate(string? name, ApiOptions options)
    {
        var errors = new List<string>();

        if (!Uri.TryCreate(options.DocsBaseUrl, UriKind.Absolute, out var docs)
            || (docs.Scheme != Uri.UriSchemeHttp && docs.Scheme != Uri.UriSchemeHttps)
            || options.DocsBaseUrl.EndsWith('/'))
        {
            errors.Add("The setting Api:DocsBaseUrl must be an absolute http or https URL with no trailing slash.");
        }

        Range(errors, "Api:MaxJsonBodyBytes", options.MaxJsonBodyBytes, 1024, 104_857_600);
        Range(errors, "Api:ForwardLimit", options.ForwardLimit, 1, 10);

        for (var i = 0; i < options.TrustedProxies.Count; i++)
        {
            if (!IPNetwork.TryParse(options.TrustedProxies[i], out _))
            {
                errors.Add($"The setting Api:TrustedProxies:{i} must be an address range in CIDR form, such as 10.0.0.0/8.");
            }
        }

        foreach (var host in options.ProxyHostList)
        {
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            {
                errors.Add("The setting Api:ProxyHosts must be a comma separated list of host names or addresses, such as caddy. Set ORVANO_PROXY_HOSTS.");
                break;
            }
        }

        var limits = options.RateLimits;
        Range(errors, "Api:RateLimits:Window", limits.Window, TimeSpan.FromSeconds(1), TimeSpan.FromHours(1));
        Range(errors, "Api:RateLimits:Anonymous", limits.Anonymous, 1, 1_000_000);
        Range(errors, "Api:RateLimits:FileUrls", limits.FileUrls, 1, 1_000_000);
        Range(errors, "Api:RateLimits:FunctionGuests", limits.FunctionGuests, 1, 1_000_000);
        Range(errors, "Api:RateLimits:SiteRequests", limits.SiteRequests, 1, 1_000_000);
        Range(errors, "Api:RateLimits:User", limits.User, 1, 1_000_000);
        Range(errors, "Api:RateLimits:Server", limits.Server, 1, 1_000_000);

        var keys = options.Idempotency;
        Range(errors, "Api:Idempotency:ClaimLock", keys.ClaimLock, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10));
        Range(errors, "Api:Idempotency:Retention", keys.Retention, TimeSpan.FromMinutes(1), TimeSpan.FromDays(7));
        if (keys.Retention <= keys.ClaimLock)
        {
            errors.Add("The setting Api:Idempotency:Retention must be longer than Api:Idempotency:ClaimLock.");
        }

        Range(errors, "Api:Idempotency:MaxStoredBodyBytes", keys.MaxStoredBodyBytes, 0, 10_485_760);
        Range(errors, "Api:Idempotency:SweepInterval", keys.SweepInterval, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1));

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void Range<T>(List<string> errors, string setting, T value, T min, T max)
        where T : IComparable<T>
    {
        if (value.CompareTo(min) < 0 || value.CompareTo(max) > 0)
        {
            errors.Add($"The setting {setting} must be from {min} to {max}.");
        }
    }
}
