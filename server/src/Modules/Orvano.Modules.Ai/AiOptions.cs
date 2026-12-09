using Microsoft.Extensions.Options;

namespace Orvano.Modules.Ai;

/// <summary>The <c>Ai</c> settings (spec 0033, "Configuration required"), validated at startup.</summary>
internal sealed class AiOptions
{
    public const string Section = "Ai";

    /// <summary>The <c>Ai:AgentTokens</c> settings.</summary>
    public AgentTokenOptions AgentTokens { get; set; } = new();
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

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
