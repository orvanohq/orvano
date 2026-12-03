using System.Globalization;
using Microsoft.Extensions.Options;

namespace Orvano.Modules.Projects;

/// <summary>The <c>Projects</c> settings (spec 0012, "Configuration required"), validated at startup.</summary>
internal sealed class ProjectsOptions
{
    public const string Section = "Projects";

    /// <summary>How many platforms one project may hold: 1 to 1000, default 100.</summary>
    public int MaxPlatformsPerProject { get; set; } = 100;

    /// <summary>How long a project delete waits for a lock before it answers <c>project.busy</c>: 1 second to 1 minute.</summary>
    public TimeSpan DeleteLockTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often each process reloads its copy of the registered web origins: 1 second to 10 minutes.</summary>
    public TimeSpan OriginsRefreshInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How many live API keys one project may hold: 1 to 1000, default 100 (spec 0013).</summary>
    public int MaxApiKeysPerProject { get; set; } = 100;

    /// <summary>The <c>Projects:ApiKeys</c> settings.</summary>
    public ApiKeysOptions ApiKeys { get; set; } = new();

    /// <summary><see cref="DeleteLockTimeout"/> as a Postgres <c>lock_timeout</c> value in whole milliseconds.</summary>
    public string DeleteLockTimeoutSetting => ((long)DeleteLockTimeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) + "ms";
}

/// <summary>The <c>Projects:ApiKeys</c> settings (spec 0013, "Configuration required").</summary>
internal sealed class ApiKeysOptions
{
    /// <summary>The longest grace period of a roll: 7 days, a constant.</summary>
    public static readonly TimeSpan MaxRollGrace = TimeSpan.FromDays(7);

    /// <summary>How stale <c>last_used_at</c> may get before a call writes it again: 1 minute to 1 day, default 5 minutes.</summary>
    public TimeSpan LastUsedInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The grace period of a roll that names none: 0 to 7 days, default 24 hours.</summary>
    public TimeSpan DefaultRollGrace { get; set; } = TimeSpan.FromDays(1);
}

internal sealed class ProjectsOptionsValidator : IValidateOptions<ProjectsOptions>
{
    public ValidateOptionsResult Validate(string? name, ProjectsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.MaxPlatformsPerProject is < 1 or > 1000)
        {
            errors.Add("The setting Projects:MaxPlatformsPerProject must be between 1 and 1000.");
        }

        if (options.DeleteLockTimeout < TimeSpan.FromSeconds(1) || options.DeleteLockTimeout > TimeSpan.FromMinutes(1))
        {
            errors.Add("The setting Projects:DeleteLockTimeout must be between 00:00:01 and 00:01:00.");
        }

        if (options.OriginsRefreshInterval < TimeSpan.FromSeconds(1) || options.OriginsRefreshInterval > TimeSpan.FromMinutes(10))
        {
            errors.Add("The setting Projects:OriginsRefreshInterval must be between 00:00:01 and 00:10:00.");
        }

        if (options.MaxApiKeysPerProject is < 1 or > 1000)
        {
            errors.Add("The setting Projects:MaxApiKeysPerProject must be between 1 and 1000.");
        }

        if (options.ApiKeys.LastUsedInterval < TimeSpan.FromMinutes(1) || options.ApiKeys.LastUsedInterval > TimeSpan.FromDays(1))
        {
            errors.Add("The setting Projects:ApiKeys:LastUsedInterval must be between 00:01:00 and 1.00:00:00.");
        }

        if (options.ApiKeys.DefaultRollGrace < TimeSpan.Zero || options.ApiKeys.DefaultRollGrace > ApiKeysOptions.MaxRollGrace)
        {
            errors.Add("The setting Projects:ApiKeys:DefaultRollGrace must be between 00:00:00 and 7.00:00:00.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
