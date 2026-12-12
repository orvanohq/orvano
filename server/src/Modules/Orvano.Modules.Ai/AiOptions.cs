using Microsoft.Extensions.Options;

namespace Orvano.Modules.Ai;

/// <summary>The <c>Ai</c> settings (spec 0033, "Configuration required"), validated at startup.</summary>
internal sealed class AiOptions
{
    public const string Section = "Ai";

    /// <summary>The <c>Ai:AgentTokens</c> settings.</summary>
    public AgentTokenOptions AgentTokens { get; set; } = new();

    /// <summary>The <c>Ai:Mcp</c> settings (spec 0035).</summary>
    public McpOptions Mcp { get; set; } = new();

    /// <summary>The <c>Ai:Approvals</c> settings (spec 0061).</summary>
    public ApprovalOptions Approvals { get; set; } = new();

    /// <summary>The <c>Ai:OAuth</c> settings (spec 0063).</summary>
    public OAuth.OAuthOptions OAuth { get; set; } = new();
}

/// <summary>The <c>Ai:Approvals</c> settings (spec 0061, "Configuration required").</summary>
internal sealed class ApprovalOptions
{
    /// <summary>Live pending approvals one project may hold: 1 to 10,000, default 100.</summary>
    public int MaxPendingPerProject { get; set; } = 100;

    /// <summary>How long an ended approval stays listed before the trim deletes it: 1 to 365 days, default 90 days.</summary>
    public TimeSpan KeepDecided { get; set; } = TimeSpan.FromDays(90);
}

/// <summary>The <c>Ai:Mcp</c> settings (spec 0035, "Configuration required").</summary>
internal sealed class McpOptions
{
    /// <summary>Whether <c>/mcp</c> answers; <see langword="false"/> answers <c>404</c> for every method. Default on.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Browser origins allowed to call <c>/mcp</c> besides the public URL's own: each scheme, host and optional port. Default none.</summary>
    public IList<string> AllowedOrigins { get; } = [];

    /// <summary>The largest <c>/mcp</c> body: 64 KiB to 16 MiB, default 1 MiB.</summary>
    public int MaxRequestBytes { get; set; } = 1024 * 1024;

    /// <summary>The largest answer a read tool returns: 16 KiB to 4 MiB, default 256 KiB.</summary>
    public int MaxResultBytes { get; set; } = 256 * 1024;

    /// <summary>How long one tool call may run: 30 seconds to 10 minutes, default 180 seconds.</summary>
    public TimeSpan ToolTimeout { get; set; } = TimeSpan.FromSeconds(180);
}

/// <summary>The <c>Ai:AgentTokens</c> settings.</summary>
internal sealed class AgentTokenOptions
{
    /// <summary>A token's life when the create names none: 5 minutes to <see cref="MaxLifetime"/>, default 8 hours.</summary>
    public TimeSpan DefaultLifetime { get; set; } = TimeSpan.FromHours(8);

    /// <summary>The longest life a token may be issued with: at most 90 days, default 30 days.</summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Live tokens one project may hold: 1 to 10,000, default 100.</summary>
    public int MaxLivePerProject { get; set; } = 100;

    /// <summary>How stale <c>last_used_at</c> may get before a call writes it again: 1 second to 1 hour, default 5 minutes.</summary>
    public TimeSpan LastUsedInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long an ended token stays listed before the trim deletes it: 1 to 365 days, default 30 days.</summary>
    public TimeSpan KeepEnded { get; set; } = TimeSpan.FromDays(30);
}

/// <summary>Checks the <c>Ai</c> settings.</summary>
internal sealed class AiOptionsValidator : IValidateOptions<AiOptions>
{
    /// <summary>The shortest life a token may be issued with.</summary>
    public static readonly TimeSpan MinLifetime = TimeSpan.FromMinutes(5);

    public ValidateOptionsResult Validate(string? name, AiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var tokens = options.AgentTokens;
        var errors = new List<string>();
        if (tokens.MaxLifetime < MinLifetime || tokens.MaxLifetime > TimeSpan.FromDays(90))
        {
            errors.Add("The setting Ai:AgentTokens:MaxLifetime must be between 00:05:00 and 90.00:00:00.");
        }
        else if (tokens.DefaultLifetime < MinLifetime || tokens.DefaultLifetime > tokens.MaxLifetime)
        {
            errors.Add("The setting Ai:AgentTokens:DefaultLifetime must be between 00:05:00 and Ai:AgentTokens:MaxLifetime.");
        }

        if (tokens.MaxLivePerProject is < 1 or > 10_000)
        {
            errors.Add("The setting Ai:AgentTokens:MaxLivePerProject must be between 1 and 10000.");
        }

        if (tokens.LastUsedInterval < TimeSpan.FromSeconds(1) || tokens.LastUsedInterval > TimeSpan.FromHours(1))
        {
            errors.Add("The setting Ai:AgentTokens:LastUsedInterval must be between 00:00:01 and 01:00:00.");
        }

        if (tokens.KeepEnded < TimeSpan.FromDays(1) || tokens.KeepEnded > TimeSpan.FromDays(365))
        {
            errors.Add("The setting Ai:AgentTokens:KeepEnded must be between 1.00:00:00 and 365.00:00:00.");
        }

        var approvals = options.Approvals;
        if (approvals.MaxPendingPerProject is < 1 or > 10_000)
        {
            errors.Add("The setting Ai:Approvals:MaxPendingPerProject must be between 1 and 10000.");
        }

        if (approvals.KeepDecided < TimeSpan.FromDays(1) || approvals.KeepDecided > TimeSpan.FromDays(365))
        {
            errors.Add("The setting Ai:Approvals:KeepDecided must be between 1.00:00:00 and 365.00:00:00.");
        }

        var mcp = options.Mcp;
        if (mcp.MaxRequestBytes is < 64 * 1024 or > 16 * 1024 * 1024)
        {
            errors.Add("The setting Ai:Mcp:MaxRequestBytes must be between 65536 and 16777216.");
        }

        if (mcp.MaxResultBytes is < 16 * 1024 or > 4 * 1024 * 1024)
        {
            errors.Add("The setting Ai:Mcp:MaxResultBytes must be between 16384 and 4194304.");
        }

        if (mcp.ToolTimeout < TimeSpan.FromSeconds(30) || mcp.ToolTimeout > TimeSpan.FromMinutes(10))
        {
            errors.Add("The setting Ai:Mcp:ToolTimeout must be between 00:00:30 and 00:10:00.");
        }

        foreach (var origin in mcp.AllowedOrigins)
        {
            if (Mcp.McpOrigins.Normalize(origin) is null)
            {
                errors.Add($"The setting Ai:Mcp:AllowedOrigins holds '{origin}', which is not an origin: give http or https, a host and an optional port, with no path or wildcard.");
            }
        }

        errors.AddRange(Ai.OAuth.OAuthOptions.Check(options.OAuth));
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
