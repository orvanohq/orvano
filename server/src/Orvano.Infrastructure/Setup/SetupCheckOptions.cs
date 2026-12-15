using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Setup;

/// <summary>The <c>Setup:Checks</c> settings (spec 0091, "Configuration required"), validated at startup.</summary>
internal sealed class SetupCheckOptions
{
    public const string Section = "Setup:Checks";

    /// <summary>How long one source may take: 5 to 60 seconds, default 15.</summary>
    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>The shortest time between two runs on one process: 1 to 300 seconds, default 5.</summary>
    public int MinIntervalSeconds { get; set; } = 5;
}

internal sealed class SetupCheckOptionsValidator : IValidateOptions<SetupCheckOptions>
{
    public ValidateOptionsResult Validate(string? name, SetupCheckOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.TimeoutSeconds is < 5 or > 60)
        {
            errors.Add("The setting Setup:Checks:TimeoutSeconds must be between 5 and 60.");
        }

        if (options.MinIntervalSeconds is < 1 or > 300)
        {
            errors.Add("The setting Setup:Checks:MinIntervalSeconds must be between 1 and 300.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
