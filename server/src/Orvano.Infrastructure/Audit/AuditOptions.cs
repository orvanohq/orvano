using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Audit;

/// <summary>The <c>Audit</c> settings (spec 0014, "Configuration required"), validated at startup.</summary>
internal sealed class AuditOptions
{
    public const string Section = "Audit";

    /// <summary>The 90 day floor: no audit row younger than this ever leaves, whatever the settings say.</summary>
    public static readonly TimeSpan Floor = TimeSpan.FromDays(90);

    /// <summary>How long audit rows are kept, at least 90 days; not set (the default) keeps them for ever.</summary>
    public TimeSpan? Retention { get; set; }

    /// <summary>The statement timeout of an audit read: 1 to 60 seconds, default 5 seconds.</summary>
    public TimeSpan QueryTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

internal sealed class AuditOptionsValidator : IValidateOptions<AuditOptions>
{
    public ValidateOptionsResult Validate(string? name, AuditOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.Retention is { } retention && retention < AuditOptions.Floor)
        {
            errors.Add("The setting Audit:Retention must be at least 90.00:00:00 (90 days) when it is set. Leave it out to keep audit events for ever.");
        }

        if (options.QueryTimeout < TimeSpan.FromSeconds(1) || options.QueryTimeout > TimeSpan.FromSeconds(60))
        {
            errors.Add("The setting Audit:QueryTimeout must be between 00:00:01 and 00:01:00.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
