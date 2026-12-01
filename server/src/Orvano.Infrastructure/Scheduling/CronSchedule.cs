using System.Diagnostics.CodeAnalysis;
using Cronos;

namespace Orvano.Infrastructure.Scheduling;

/// <summary>
/// A 5 field cron line in an IANA time zone (spec 0008, "The scheduler"), read with Cronos. Cronos decides what happens
/// at a daylight saving shift: a skipped local time runs at the next valid moment, and a repeated one runs once.
/// </summary>
public sealed class CronSchedule
{
    private readonly CronExpression _expression;
    private readonly TimeZoneInfo _zone;

    private CronSchedule(string cron, CronExpression expression, TimeZoneInfo zone)
    {
        Cron = cron;
        _expression = expression;
        _zone = zone;
    }

    /// <summary>The cron line as given.</summary>
    public string Cron { get; }

    /// <summary>The time zone's ID, such as <c>Europe/Amsterdam</c>.</summary>
    public string TimeZone => _zone.Id;

    /// <summary>
    /// Reads a cron line and a time zone. On failure, <paramref name="error"/> says what is wrong, in a sentence that
    /// can go straight into an exception.
    /// </summary>
    public static bool TryParse(string? cron, string? timeZone, [NotNullWhen(true)] out CronSchedule? schedule, [NotNullWhen(false)] out string? error)
    {
        schedule = null;
        if (string.IsNullOrWhiteSpace(cron) || cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 5)
        {
            error = $"The cron line '{cron}' needs exactly 5 fields: minute, hour, day of month, month and day of week.";
            return false;
        }

        CronExpression expression;
        try
        {
            expression = CronExpression.Parse(cron.Trim(), CronFormat.Standard);
        }
        catch (CronFormatException exception)
        {
            error = $"The cron line '{cron}' cannot be read: {exception.Message}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(timeZone))
        {
            error = "The time zone is empty. Use an IANA name, such as UTC or Europe/Amsterdam.";
            return false;
        }

        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            error = $"The time zone '{timeZone}' is unknown. Use an IANA name, such as UTC or Europe/Amsterdam.";
            return false;
        }

        schedule = new CronSchedule(cron.Trim(), expression, zone);
        error = null;
        return true;
    }

    /// <summary>Reads a cron line and a time zone, or throws <see cref="ArgumentException"/> that says what is wrong.</summary>
    public static CronSchedule Parse(string cron, string timeZone) =>
        TryParse(cron, timeZone, out var schedule, out var error) ? schedule : throw new ArgumentException(error, nameof(cron));

    /// <summary>The next time strictly after <paramref name="after"/>, in UTC, or <see langword="null"/> when there is none.</summary>
    public DateTimeOffset? Next(DateTimeOffset after) =>
        _expression.GetNextOccurrence(after, _zone, inclusive: false)?.ToUniversalTime();
}
