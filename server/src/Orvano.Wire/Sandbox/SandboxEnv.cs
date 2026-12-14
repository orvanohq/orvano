namespace Orvano.Wire.Sandbox;

/// <summary>
/// The environment variable names the sandbox sets itself (spec 0053, AC-6), shared by the executor, which refuses
/// them in an invocation's <c>env</c>, and by <c>orvano</c>, which refuses them as secret names (spec 0060, AC-7).
/// </summary>
public static class SandboxEnv
{
    /// <summary>
    /// Whether a function's <c>env</c> may never set <paramref name="name"/>: <c>PORT</c>, <c>HOME</c>, <c>PATH</c>,
    /// <c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c>, <c>NO_PROXY</c>, <c>ORVANO_SANDBOX</c> and <c>ORVANO_SANDBOX_*</c>, in any case.
    /// </summary>
    public static bool IsReserved(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var upper = name.ToUpperInvariant();
        return upper is "PORT" or "HOME" or "PATH" or "HTTP_PROXY" or "HTTPS_PROXY" or "NO_PROXY" or "ORVANO_SANDBOX"
            || upper.StartsWith("ORVANO_SANDBOX_", StringComparison.Ordinal);
    }

    /// <summary>The names Orvano itself sets for a site instance (spec 0082, AC-11).</summary>
    public static IReadOnlyList<string> SiteNames { get; } = ["ORVANO_ENVIRONMENT", "ORVANO_SITE", "ORVANO_DEPLOYMENT", "ORVANO_API_URL"];

    /// <summary>
    /// Whether a site instance's <c>env</c> may never hold <paramref name="name"/> from a site env map or a secret
    /// (spec 0082, AC-9 and AC-11): every name <see cref="IsReserved"/> holds, <c>NODE_OPTIONS</c>, <c>NODE_ENV</c>,
    /// <c>HOSTNAME</c>, <c>LD_PRELOAD</c>, <c>LD_LIBRARY_PATH</c> and every <c>ORVANO_</c> name but <see cref="SiteNames"/>,
    /// in any case. The executor refuses them; <c>orvano</c> leaves them out.
    /// </summary>
    public static bool IsReservedForSites(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (IsReserved(name))
        {
            return true;
        }

        var upper = name.ToUpperInvariant();
        if (upper is "NODE_OPTIONS" or "NODE_ENV" or "HOSTNAME" or "LD_PRELOAD" or "LD_LIBRARY_PATH")
        {
            return true;
        }

        return upper.StartsWith("ORVANO_", StringComparison.Ordinal) && !SiteNames.Contains(name, StringComparer.Ordinal);
    }
}
