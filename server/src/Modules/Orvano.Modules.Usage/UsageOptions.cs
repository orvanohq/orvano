using Microsoft.Extensions.Options;

namespace Orvano.Modules.Usage;

/// <summary>The <c>Usage</c> settings (spec 0084, "Configuration required"), validated at startup.</summary>
internal sealed class UsageOptions
{
    public const string Section = "Usage";

    /// <summary>How often the pending counts are written: 1 second to 5 minutes, default 60 seconds.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The most project and hour keys one process holds in memory: 1,000 to 10,000,000, default 100,000.</summary>
    public int MaxPendingKeys { get; set; } = 100_000;

    /// <summary>How long hour rows are kept: whole days from 8 to 90, default 30.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>The <c>Usage:Health</c> settings.</summary>
    public UsageHealthOptions Health { get; set; } = new();
}

/// <summary>The <c>Usage:Health</c> settings: when the error rate becomes a health issue (AC-8).</summary>
internal sealed class UsageHealthOptions
{
    /// <summary>The share of errors that is an issue: above 0 and at most 1, default 0.05.</summary>
    public double ErrorRate { get; set; } = 0.05;

    /// <summary>The fewest requests over the last two hour buckets before the rate counts: 1 and up, default 100.</summary>
    public long MinRequests { get; set; } = 100;
}

/// <summary>Checks the <c>Usage</c> settings; each error names its setting.</summary>
internal sealed class UsageOptionsValidator : IValidateOptions<UsageOptions>
{
    public ValidateOptionsResult Validate(string? name, UsageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.FlushInterval < TimeSpan.FromSeconds(1) || options.FlushInterval > TimeSpan.FromMinutes(5))
        {
            errors.Add("The setting Usage:FlushInterval must be between 00:00:01 and 00:05:00.");
        }

        if (options.MaxPendingKeys is < 1_000 or > 10_000_000)
        {
            errors.Add("The setting Usage:MaxPendingKeys must be between 1000 and 10000000.");
        }

        if (options.Retention < TimeSpan.FromDays(8) || options.Retention > TimeSpan.FromDays(90) || options.Retention.Ticks % TimeSpan.TicksPerDay != 0)
        {
            errors.Add("The setting Usage:Retention must be whole days between 8.00:00:00 and 90.00:00:00.");
        }

        if (!(options.Health.ErrorRate > 0 && options.Health.ErrorRate <= 1))
        {
            errors.Add("The setting Usage:Health:ErrorRate must be above 0 and at most 1.");
        }

        if (options.Health.MinRequests < 1)
        {
            errors.Add("The setting Usage:Health:MinRequests must be at least 1.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
