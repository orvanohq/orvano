namespace Orvano.Infrastructure.Pipeline;

/// <summary>The <c>Events</c> settings (spec 0008, "Configuration required"). Every one is optional and checked at startup.</summary>
public sealed class EventsOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Events";

    /// <summary>How long the relay and each consumer wait for a signal before they look anyway. 100 ms to 1 minute.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Outbox rows the relay moves per call. 1 to 5000.</summary>
    public int RelayBatchSize { get; set; } = 500;

    /// <summary>Events a consumer gets per call in batch mode. 1 to 2000.</summary>
    public int ConsumerBatchSize { get; set; } = 200;

    /// <summary>Tries of one event before it is parked. 1 to 20.</summary>
    public int ConsumerMaxAttempts { get; set; } = 5;

    /// <summary>How long the log keeps an event every consumer has passed. 5 minutes to 30 days.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How long a parked event is kept. 1 hour to 90 days.</summary>
    public TimeSpan DeadRetention { get; set; } = TimeSpan.FromDays(7);
}

/// <summary>The <c>Jobs</c> settings (spec 0008). Every one is optional and checked at startup.</summary>
public sealed class JobsOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Jobs";

    /// <summary>Jobs this process runs at once. 1 to 64.</summary>
    public int Concurrency { get; set; } = 8;

    /// <summary>How long the runner waits for a signal before it looks anyway. 100 ms to 1 minute.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a claim lasts without a heartbeat. 10 seconds to 10 minutes.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long running jobs get to finish on a clean stop. 0 to 5 minutes.</summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a dead job is kept. 1 hour to 90 days.</summary>
    public TimeSpan DeadRetention { get; set; } = TimeSpan.FromDays(7);
}

/// <summary>The <c>Scheduler</c> settings (spec 0008). Optional and checked at startup.</summary>
public sealed class SchedulerOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Scheduler";

    /// <summary>How often the scheduler looks for due schedules. 100 ms to 1 minute.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);
}
