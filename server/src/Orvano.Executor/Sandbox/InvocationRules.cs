using System.Text.RegularExpressions;
using Orvano.Executor.Api;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>The input rules of an invocation (spec 0053, AC-6), checked before anything else happens.</summary>
internal static partial class InvocationRules
{
    public const int MaxHeaders = 100;
    public const int MaxHeaderBytes = 32 * 1024;
    public const int MaxEnv = 100;
    public const int MaxEnvBytes = 64 * 1024;

    /// <summary>The headers never forwarded either way, besides those a <c>Connection</c> header names.</summary>
    public static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Host", "Content-Length",
    };

    /// <exception cref="SandboxProblemException">A field breaks a rule.</exception>
    public static void Check(SandboxInvocationRequest? request, SandboxSettings settings)
    {
        if (request?.Request is null || request.Limits is null)
        {
            throw Invalid("the body must hold project_id, image_id, key, limits and request");
        }

        if (!SandboxNames.IsProjectId(request.ProjectId))
        {
            throw Invalid("project_id is not a project ID");
        }

        if (request.ImageId is null || !ImageId().IsMatch(request.ImageId))
        {
            throw Invalid("image_id is not a sha256 image ID");
        }

        if (request.Key is null || request.Key.Length is < 1 or > 128 || request.Key.Any(c => c is < (char)0x21 or > (char)0x7e))
        {
            throw Invalid("key must be 1 to 128 printable ASCII characters");
        }

        var http = request.Request;
        if (http.Method is null || !Method().IsMatch(http.Method))
        {
            throw Invalid("request.method must be 1 to 16 uppercase letters");
        }

        if (http.Path is null || !http.Path.StartsWith('/') || System.Text.Encoding.UTF8.GetByteCount(http.Path) > 2048 || http.Path.Any(c => c <= ' ' || c is '#' or '\\' or (char)0x7f))
        {
            throw Invalid("request.path must start with / and hold no space, control character, # or backslash, at most 2048 bytes");
        }

        if (http.Query is not null && (System.Text.Encoding.UTF8.GetByteCount(http.Query) > 8192 || http.Query.Any(c => c <= ' ' || c is '#' or (char)0x7f)))
        {
            throw Invalid("request.query must hold no space, control character or #, at most 8192 bytes");
        }

        if (http.Headers is { } headers)
        {
            if (headers.Count > MaxHeaders || headers.Sum(h => h.Key.Length + (h.Value?.Length ?? 0)) > MaxHeaderBytes)
            {
                throw Invalid("request.headers may hold at most 100 headers and 32 KiB");
            }

            foreach (var (name, value) in headers)
            {
                if (!IsToken(name) || value is null || value.Any(c => (c < ' ' && c != '\t') || c == (char)0x7f))
                {
                    throw Invalid("request.headers holds a name that is not an HTTP token or a value with a control character");
                }

                if (name.Equals(SandboxCallMarkers.Header, StringComparison.OrdinalIgnoreCase))
                {
                    // Spec 0062, AC-12: the executor alone sets the call's markers.
                    throw Invalid($"request.headers may not hold {SandboxCallMarkers.Header}: the executor sets it");
                }
            }
        }

        if (request.Env is { } env)
        {
            if (env.Count > MaxEnv || env.Sum(e => e.Key.Length + (e.Value?.Length ?? 0)) > MaxEnvBytes)
            {
                throw Invalid("env may hold at most 100 variables and 64 KiB");
            }

            foreach (var (name, value) in env)
            {
                if (!EnvName().IsMatch(name) || value is null || value.Contains('\0'))
                {
                    throw Invalid("env names must match ^[A-Za-z_][A-Za-z0-9_]{0,127}$ and values hold no NUL");
                }

                if (SandboxEnv.IsReserved(name))
                {
                    throw Invalid($"env may not set {name}: the sandbox sets it");
                }
            }
        }

        var limits = request.Limits;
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

        if (limits.Concurrency < 1 || limits.Concurrency > settings.MaxContainersPerProject)
        {
            throw OutOfRange($"limits.concurrency must be from 1 to {settings.MaxContainersPerProject}");
        }

        if (http.BodyBase64 is { } body && DecodedLength(body) > settings.MaxBodyBytes)
        {
            throw new SandboxProblemException(SandboxErrors.BodyTooLarge);
        }
    }

    /// <summary>The byte count a base64 text decodes to (its padding counted off); the decode itself checks the rest.</summary>
    private static long DecodedLength(string base64) =>
        ((long)base64.Length / 4 * 3) - (base64.EndsWith("==", StringComparison.Ordinal) ? 2 : base64.EndsWith('=') ? 1 : 0);

    public static bool IsToken(string text) =>
        text.Length is > 0 and <= 256 && text.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));

    private static SandboxProblemException Invalid(string detail) => new(SandboxErrors.InvalidRequest, detail);

    private static SandboxProblemException OutOfRange(string detail) => new(SandboxErrors.LimitOutOfRange, detail);

    [GeneratedRegex("^sha256:[a-f0-9]{64}\\z", RegexOptions.CultureInvariant)]
    public static partial Regex ImageId();

    [GeneratedRegex("^[A-Z]{1,16}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Method();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex EnvName();
}
