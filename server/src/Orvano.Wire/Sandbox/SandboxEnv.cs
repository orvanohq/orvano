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
}
