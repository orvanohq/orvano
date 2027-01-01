using System.Text;
using System.Text.RegularExpressions;
using Orvano.Executor.Api;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>The input rules of a site request (spec 0082, AC-9), checked before anything else happens.</summary>
internal static partial class SiteRequestRules
{
    public const int MaxEnv = 200;
    public const int MaxEnvBytes = 128 * 1024;
    public const int MaxTargetBytes = 8 * 1024;
    public const int MaxHostBytes = 255;

    /// <summary>The headers a site request's pairs may never name, besides <see cref="InvocationRules.HopByHop"/>.</summary>
    private static readonly HashSet<string> Framing = new(StringComparer.OrdinalIgnoreCase) { "Host", "Content-Length", "Transfer-Encoding" };

    /// <exception cref="SandboxProblemException">A field breaks a rule.</exception>
    public static void Check(SandboxSiteRequest? request, SandboxSettings settings)
    {
        if (request?.Request is null || request.Limits is null)
        {
            throw Invalid("the spec must hold project_id, image_id, key, limits and request");
        }

        if (!SandboxNames.IsProjectId(request.ProjectId))
        {
            throw Invalid("project_id is not a project ID");
        }

        if (request.ImageId is null || !InvocationRules.ImageId().IsMatch(request.ImageId))
        {
            throw Invalid("image_id is not a sha256 image ID");
        }

        if (request.Key is null || !Key().IsMatch(request.Key))
        {
            throw Invalid("key must be a deployment ID, a colon, then production or preview");
        }

        CheckHttp(request.Request);
        CheckEnv(request.Env);
        CheckLimits(request.Limits, settings);
    }

    private static void CheckHttp(SandboxSiteHttp http)
    {
        if (http.Method is null || !InvocationRules.IsToken(http.Method) || http.Method.Length > 32
            || http.Method is "CONNECT" or "TRACE")
        {
            throw Invalid("request.method must be an HTTP token other than CONNECT and TRACE");
        }

        if (http.Path is null || !http.Path.StartsWith('/') || http.Path.Any(IsControlOrSpace)
            || (http.Query is not null && http.Query.Any(IsControlOrSpace)))
        {
            throw Invalid("request.path must start with / and request.path and request.query may hold no control character or space");
        }

        if (Encoding.UTF8.GetByteCount(http.Path) + Encoding.UTF8.GetByteCount(http.Query ?? "") > MaxTargetBytes)
        {
            throw Invalid("request.path and request.query may hold at most 8 KiB together");
        }

        if (http.Host is null || http.Host.Length == 0 || Encoding.UTF8.GetByteCount(http.Host) > MaxHostBytes
            || http.Host.Any(c => IsControlOrSpace(c) || c is '/' or '@' or '\\'))
        {
            throw Invalid("request.host must be a host name or address with an optional port, at most 255 bytes");
        }

        var headers = http.Headers ?? [];
        if (headers.Count > InvocationRules.MaxHeaders || headers.Sum(h => (h?.Name?.Length ?? 0) + (h?.Value?.Length ?? 0)) > InvocationRules.MaxHeaderBytes)
        {
            throw Invalid("request.headers may hold at most 100 headers and 32 KiB");
        }

        foreach (var header in headers)
        {
            if (header?.Name is null || !InvocationRules.IsToken(header.Name) || header.Value is null
                || header.Value.Any(c => c is '\r' or '\n' or '\0'))
            {
                throw Invalid("request.headers holds a name that is not an HTTP token or a value with CR, LF or NUL");
            }

            if (Framing.Contains(header.Name) || InvocationRules.HopByHop.Contains(header.Name)
                || header.Name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
                || header.Name.Equals(SandboxCallMarkers.Header, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid($"request.headers may not hold {header.Name}: the executor frames the request");
            }
        }
    }

    private static void CheckEnv(IReadOnlyDictionary<string, string>? env)
    {
        if (env is null)
        {
            return;
        }

        if (env.Count > MaxEnv || env.Sum(e => Encoding.UTF8.GetByteCount(e.Key) + Encoding.UTF8.GetByteCount(e.Value ?? "")) > MaxEnvBytes)
        {
            throw Invalid("env may hold at most 200 variables and 128 KiB");
        }

        foreach (var (name, value) in env)
        {
            if (!EnvName().IsMatch(name) || value is null || value.Contains('\0'))
            {
                throw Invalid("env names must match ^[A-Za-z_][A-Za-z0-9_]{0,127}$ and values hold no NUL");
            }

            if (SandboxEnv.IsReservedForSites(name))
            {
                throw Invalid($"env may not set {name}: the sandbox or the runtime sets it");
            }
        }
    }

    private static void CheckLimits(SandboxSiteLimits limits, SandboxSettings settings)
    {
        if (limits.MemoryMb < 64 || limits.MemoryMb > settings.MaxMemoryMb)
        {
            throw OutOfRange($"limits.memory_mb must be from 64 to {settings.MaxMemoryMb}");
        }

        if (double.IsNaN(limits.Cpus) || limits.Cpus < 0.1 || limits.Cpus > settings.MaxCpus)
        {
            throw OutOfRange($"limits.cpus must be from 0.1 to {settings.MaxCpus}");
        }

        if (limits.TimeoutMs is < 1000 or > 300_000)
        {
            throw OutOfRange("limits.timeout_ms must be from 1000 to 300000");
        }

        if (limits.MaxDurationMs < limits.TimeoutMs || limits.MaxDurationMs > settings.MaxSiteDuration.TotalMilliseconds)
        {
            throw OutOfRange($"limits.max_duration_ms must be from limits.timeout_ms to {(long)settings.MaxSiteDuration.TotalMilliseconds}");
        }

        if (limits.Instances < 1 || limits.Instances > settings.MaxContainersPerProject)
        {
            throw OutOfRange($"limits.instances must be from 1 to {settings.MaxContainersPerProject}");
        }

        if (limits.RequestsPerInstance < 1 || limits.RequestsPerInstance > settings.MaxRequestsPerInstance)
        {
            throw OutOfRange($"limits.requests_per_instance must be from 1 to {settings.MaxRequestsPerInstance}");
        }

        if (limits.MaxBodyBytes < 0 || limits.MaxBodyBytes > settings.MaxSiteBodyBytes)
        {
            throw OutOfRange($"limits.max_body_bytes must be from 0 to {settings.MaxSiteBodyBytes}");
        }
    }

    private static bool IsControlOrSpace(char c) => c <= ' ' || c == (char)0x7f;

    private static SandboxProblemException Invalid(string detail) => new(SandboxErrors.InvalidRequest, detail);

    private static SandboxProblemException OutOfRange(string detail) => new(SandboxErrors.LimitOutOfRange, detail);

    [GeneratedRegex("^sdp_[0-9a-hjkmnp-tv-z]{26}:(production|preview)\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Key();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex EnvName();
}
