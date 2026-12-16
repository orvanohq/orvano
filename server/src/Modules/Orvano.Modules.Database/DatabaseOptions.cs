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

    /// <summary>The <c>Database:Sql</c> settings (spec 0039).</summary>
    public SqlOptions Sql { get; set; } = new();

    /// <summary>The <c>Database:Databases</c> settings (spec 0094).</summary>
    public DatabasesOptions Databases { get; set; } = new();
}

/// <summary>The <c>Database:Databases</c> settings: a project's databases (spec 0094, "Configuration required").</summary>
internal sealed class DatabasesOptions
{
    /// <summary>The most databases one project holds, <c>default</c> included: 1 to 1,000, default 20.</summary>
    public int MaxPerProject { get; set; } = 20;

    /// <summary>How long a database delete waits for a lock before it answers <c>db.database_busy</c>: 1 to 60 seconds, default 5 seconds.</summary>
    public TimeSpan DeleteLockTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>The <c>Database:Transactions</c> settings (spec 0038, "Configuration required").</summary>
internal sealed class TransactionsOptions
{
    /// <summary>The bound on one server transaction, from opening it to the moment before the commit: 1 second to 2 minutes, default 30 seconds.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>The <c>Database:Sql</c> settings: the SQL console's bounds (spec 0039, "Configuration required").</summary>
internal sealed class SqlOptions
{
    /// <summary>The statement timeout of one console query: 1 to 60 seconds, default 10 seconds.</summary>
    public TimeSpan StatementTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How many console queries may run at once in the process: 1 to 64, default 4.</summary>
    public int MaxConcurrent { get; set; } = 4;

    /// <summary>The cap on one result's values, in UTF-8 bytes: 64 KiB to 16 MiB, default 4 MiB.</summary>
    public int MaxResultBytes { get; set; } = 4 * 1024 * 1024;
}

/// <summary>The <c>Database:Migrations</c> settings.</summary>
internal sealed class MigrationsOptions
{
    /// <summary>How long a plan can be applied: 5 minutes to 7 days, default 24 hours.</summary>
    public TimeSpan PlanLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The bound on one apply's statements together: 10 seconds to 10 minutes, default 2 minutes.</summary>
    public TimeSpan ApplyTimeout { get; set; } = TimeSpan.FromMinutes(2);
}

/// <summary>Checks the <c>Database:Migrations</c>, <c>Database:Transactions</c>, <c>Database:Sql</c> and <c>Database:Databases</c> settings.</summary>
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

        if (options.Sql.StatementTimeout < TimeSpan.FromSeconds(1) || options.Sql.StatementTimeout > TimeSpan.FromSeconds(60))
        {
            errors.Add("The setting Database:Sql:StatementTimeout must be between 00:00:01 and 00:01:00.");
        }

        if (options.Sql.MaxConcurrent is < 1 or > 64)
        {
            errors.Add("The setting Database:Sql:MaxConcurrent must be between 1 and 64.");
        }

        if (options.Sql.MaxResultBytes is < 64 * 1024 or > 16 * 1024 * 1024)
        {
            errors.Add("The setting Database:Sql:MaxResultBytes must be between 65536 and 16777216.");
        }

        if (options.Databases.MaxPerProject is < 1 or > 1_000)
        {
            errors.Add("The setting Database:Databases:MaxPerProject must be between 1 and 1000.");
        }

        if (options.Databases.DeleteLockTimeout < TimeSpan.FromSeconds(1) || options.Databases.DeleteLockTimeout > TimeSpan.FromSeconds(60))
        {
            errors.Add("The setting Database:Databases:DeleteLockTimeout must be between 00:00:01 and 00:01:00.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
