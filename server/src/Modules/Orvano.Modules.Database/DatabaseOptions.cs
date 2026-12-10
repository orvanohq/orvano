using Microsoft.Extensions.Options;

namespace Orvano.Modules.Database;

/// <summary>The <c>Database</c> settings of the Database module (spec 0028, "Configuration required"), validated at startup.</summary>
internal sealed class DatabaseModuleOptions
{
    public const string Section = "Database";

    /// <summary>The <c>Database:Migrations</c> settings.</summary>
    public MigrationsOptions Migrations { get; set; } = new();

    /// <summary>The <c>Database:Transactions</c> settings (spec 0038).</summary>
    public TransactionsOptions Transactions { get; set; } = new();
}

/// <summary>The <c>Database:Transactions</c> settings (spec 0038, "Configuration required").</summary>
internal sealed class TransactionsOptions
{
    /// <summary>The bound on one server transaction, from opening it to the moment before the commit: 1 second to 2 minutes, default 30 seconds.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>The <c>Database:Migrations</c> settings.</summary>
internal sealed class MigrationsOptions
{
    /// <summary>How long a plan can be applied: 5 minutes to 7 days, default 24 hours.</summary>
    public TimeSpan PlanLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The bound on one apply's statements together: 10 seconds to 10 minutes, default 2 minutes.</summary>
    public TimeSpan ApplyTimeout { get; set; } = TimeSpan.FromMinutes(2);
}

/// <summary>Checks the <c>Database:Migrations</c> and <c>Database:Transactions</c> settings.</summary>
internal sealed class DatabaseModuleOptionsValidator : IValidateOptions<DatabaseModuleOptions>
{
    public ValidateOptionsResult Validate(string? name, DatabaseModuleOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.Migrations.PlanLifetime < TimeSpan.FromMinutes(5) || options.Migrations.PlanLifetime > TimeSpan.FromDays(7))
        {
            errors.Add("The setting Database:Migrations:PlanLifetime must be between 00:05:00 and 7.00:00:00.");
        }

        if (options.Migrations.ApplyTimeout < TimeSpan.FromSeconds(10) || options.Migrations.ApplyTimeout > TimeSpan.FromMinutes(10))
        {
            errors.Add("The setting Database:Migrations:ApplyTimeout must be between 00:00:10 and 00:10:00.");
        }

        if (options.Transactions.Timeout < TimeSpan.FromSeconds(1) || options.Transactions.Timeout > TimeSpan.FromMinutes(2))
        {
            errors.Add("The setting Database:Transactions:Timeout must be between 00:00:01 and 00:02:00.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
