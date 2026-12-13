using Microsoft.Extensions.Options;

namespace Orvano.Modules.Logs;

/// <summary>The <c>Logs</c> settings (spec 0065, "Configuration required"), validated at startup.</summary>
internal sealed class LogsOptions
{
    public const string Section = "Logs";

    /// <summary>How long entries are kept: whole days from 1 to 30, default 7.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>The <c>Logs:Buffer</c> settings.</summary>
    public LogBufferOptions Buffer { get; set; } = new();

    /// <summary>The <c>Logs:Writer</c> settings.</summary>
    public LogWriterOptions Writer { get; set; } = new();

    /// <summary>The <c>Logs:Limits</c> settings.</summary>
    public LogLimitsOptions Limits { get; set; } = new();

    /// <summary>The <c>Logs:Search</c> settings.</summary>
    public LogSearchOptions Search { get; set; } = new();
}

/// <summary>The <c>Logs:Buffer</c> settings.</summary>
internal sealed class LogBufferOptions
{
    /// <summary>The most entries one process holds before writing them: 1,000 to 1,000,000, default 20,000.</summary>
    public int Capacity { get; set; } = 20_000;
}

/// <summary>The <c>Logs:Writer</c> settings.</summary>
internal sealed class LogWriterOptions
{
    /// <summary>The most entries one flush writes: 10 to 10,000, default 1,000.</summary>
    public int BatchSize { get; set; } = 1_000;

    /// <summary>How long the oldest waiting entry waits before a flush: 100 ms to 10 s, default 1 s.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long the writer waits after a failed flush: 1 s to 1 min, default 5 s.</summary>
    public TimeSpan FailureBackoff { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>The <c>Logs:Limits</c> settings: per project and per process, a fixed minute or a UTC day.</summary>
internal sealed class LogLimitsOptions
{
    /// <summary><c>api</c> entries a minute per project: 1 to 1,000,000, default 3,000.</summary>
    public int ApiPerMinute { get; set; } = 3_000;

    /// <summary>The share of <see cref="ApiPerMinute"/> for guests and anonymous requests: 0 to <see cref="ApiPerMinute"/>, default 1,000.</summary>
    public int GuestPerMinute { get; set; } = 1_000;

    /// <summary><c>functions</c> entries a minute per project: 1 to 1,000,000, default 3,000.</summary>
    public int FunctionsPerMinute { get; set; } = 3_000;

    /// <summary>Entries a UTC day per project: 1 to 100,000,000, default 500,000.</summary>
    public int PerDay { get; set; } = 500_000;

    /// <summary>Entries a minute across all projects: 1 to 10,000,000, default 60,000.</summary>
    public int ProcessPerMinute { get; set; } = 60_000;
}

/// <summary>The <c>Logs:Search</c> settings.</summary>
internal sealed class LogSearchOptions
{
    /// <summary>The widest range one search reads without <c>request_id</c>: 1 minute to <c>Logs:Retention</c>, default 1 day.</summary>
    public TimeSpan MaxRange { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How long one search may run: 1 to 60 seconds, default 5.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Searches a minute per caller and project: 1 to 10,000, default 60.</summary>
    public int PerMinute { get; set; } = 60;

    /// <summary>Searches one process runs at once: 1 to 64, default 4.</summary>
    public int MaxConcurrent { get; set; } = 4;
}

/// <summary>Checks the <c>Logs</c> settings; each error names its setting.</summary>
internal sealed class LogsOptionsValidator : IValidateOptions<LogsOptions>
{
    public ValidateOptionsResult Validate(string? name, LogsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.Retention < TimeSpan.FromDays(1) || options.Retention > TimeSpan.FromDays(30) || options.Retention.Ticks % TimeSpan.TicksPerDay != 0)
        {
            errors.Add("The setting Logs:Retention must be whole days between 1.00:00:00 and 30.00:00:00.");
        }

        Range(errors, "Logs:Buffer:Capacity", options.Buffer.Capacity, 1_000, 1_000_000);
        Range(errors, "Logs:Writer:BatchSize", options.Writer.BatchSize, 10, 10_000);
        Range(errors, "Logs:Writer:FlushInterval", options.Writer.FlushInterval, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10));
        Range(errors, "Logs:Writer:FailureBackoff", options.Writer.FailureBackoff, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        Range(errors, "Logs:Limits:ApiPerMinute", options.Limits.ApiPerMinute, 1, 1_000_000);
        Range(errors, "Logs:Limits:GuestPerMinute", options.Limits.GuestPerMinute, 0, Math.Max(0, options.Limits.ApiPerMinute));
        Range(errors, "Logs:Limits:FunctionsPerMinute", options.Limits.FunctionsPerMinute, 1, 1_000_000);
        Range(errors, "Logs:Limits:PerDay", options.Limits.PerDay, 1, 100_000_000);
        Range(errors, "Logs:Limits:ProcessPerMinute", options.Limits.ProcessPerMinute, 1, 10_000_000);
        Range(errors, "Logs:Search:MaxRange", options.Search.MaxRange, TimeSpan.FromMinutes(1), options.Retention);
        Range(errors, "Logs:Search:Timeout", options.Search.Timeout, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
        Range(errors, "Logs:Search:PerMinute", options.Search.PerMinute, 1, 10_000);
        Range(errors, "Logs:Search:MaxConcurrent", options.Search.MaxConcurrent, 1, 64);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void Range(List<string> errors, string setting, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            errors.Add($"The setting {setting} must be between {min} and {max}.");
        }
    }

    private static void Range(List<string> errors, string setting, TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value < min || value > max)
        {
            errors.Add($"The setting {setting} must be between {min:c} and {max:c}.");
        }
    }
}
