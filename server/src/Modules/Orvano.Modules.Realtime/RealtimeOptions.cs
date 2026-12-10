using Microsoft.Extensions.Options;

namespace Orvano.Modules.Realtime;

/// <summary>Settings under <c>Realtime:</c> (specs 0042, 0044 and 0046, "Configuration required"), checked at startup.</summary>
internal sealed class RealtimeOptions
{
    public const string Section = "Realtime";

    /// <summary>How long a new socket may wait before its first message, which must be <c>auth</c>.</summary>
    public TimeSpan AuthTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The most connections one process holds.</summary>
    public int MaxConnections { get; set; } = 10_000;

    /// <summary>The most connections that have not finished <c>auth</c>, for the whole process.</summary>
    public int MaxPendingConnections { get; set; } = 1_000;

    /// <summary>The most signed in connections of one project.</summary>
    public int MaxConnectionsPerProject { get; set; } = 5_000;

    /// <summary>The most connections from one client address.</summary>
    public int MaxConnectionsPerAddress { get; set; } = 50;

    /// <summary>The most connections of one user, key or agent token.</summary>
    public int MaxConnectionsPerCredential { get; set; } = 20;

    /// <summary>The most subscriptions on one connection.</summary>
    public int MaxSubscriptions { get; set; } = 100;

    /// <summary>The largest frame the server reads; a larger one closes with 1009.</summary>
    public int MaxMessageBytes { get; set; } = 16 * 1024;

    /// <summary>The most messages a client may send per 10 seconds.</summary>
    public int MaxMessagesPerWindow { get; set; } = 100;

    /// <summary>The largest event frame; a larger one is sent as the row's ID with <c>truncated</c>.</summary>
    public int MaxEventBytes { get; set; } = 64 * 1024;

    /// <summary>The most frames waiting to be sent on one connection.</summary>
    public int SendQueueMessages { get; set; } = 1_000;

    /// <summary>The most bytes waiting to be sent on one connection.</summary>
    public int SendQueueBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>How often the server pings a quiet peer.</summary>
    public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>How long after a ping a silent peer is dropped.</summary>
    public TimeSpan KeepAliveTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How often a signed in connection runs its credential check again, with up to 20% jitter.</summary>
    public TimeSpan RecheckInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The widest position window the dispatcher reads at once.</summary>
    public int DispatchBatchSize { get; set; } = 500;

    /// <summary>How long the dispatcher waits for one project's rules before it closes that project's connections.</summary>
    public TimeSpan RulesLoadTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long the log may fail to read before every connection closes with 4011.</summary>
    public TimeSpan MaxDispatchOutage { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most subscriptions one room channel holds on this process (spec 0044), counted per channel.</summary>
    public int MaxRoomSubscribers { get; set; } = 500;

    /// <summary>The most presence members one room holds on this process.</summary>
    public int MaxPresenceMembers { get; set; } = 100;

    /// <summary>The largest presence state, counted on the text as received.</summary>
    public int MaxPresenceStateBytes { get; set; } = 1024;

    /// <summary>The largest broadcast payload, counted on the text as received.</summary>
    public int MaxBroadcastBytes { get; set; } = 8 * 1024;

    /// <summary>The most presence and broadcast messages one connection may send per 10 seconds.</summary>
    public int MaxRoomSendsPerWindow { get; set; } = 50;

    /// <summary>The most presence and broadcast frames one project's rooms may queue per second on this process.</summary>
    public int MaxRoomFramesPerSecond { get; set; } = 20_000;

    /// <summary>How old a resume cursor may be, from when the server issued it (spec 0046).</summary>
    public TimeSpan ResumeWindow { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The most log positions a resume may read past its cursor.</summary>
    public int ResumeMaxScan { get; set; } = 100_000;

    /// <summary>The most event frames one resume replays (and never more than half of <see cref="SendQueueMessages"/>); more answers <c>realtime.resume_expired</c>.</summary>
    public int ResumeMaxEvents { get; set; } = 500;

    /// <summary>The most replays that run at once on this process.</summary>
    public int MaxConcurrentResumes { get; set; } = 8;

    /// <summary>How long a resume waits for a replay slot.</summary>
    public TimeSpan ResumeQueueTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest one replay may take, its log reads and rules load included.</summary>
    public TimeSpan ResumeTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>The ranges of spec 0042; a setting outside them stops startup with a message naming it.</summary>
internal sealed class RealtimeOptionsValidator : IValidateOptions<RealtimeOptions>
{
    public ValidateOptionsResult Validate(string? name, RealtimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        Range(errors, "AuthTimeout", options.AuthTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
        Range(errors, "MaxConnections", options.MaxConnections, 1, 1_000_000);
        Range(errors, "MaxPendingConnections", options.MaxPendingConnections, 1, options.MaxConnections, "Realtime:MaxConnections");
        Range(errors, "MaxConnectionsPerProject", options.MaxConnectionsPerProject, 1, options.MaxConnections, "Realtime:MaxConnections");
        Range(errors, "MaxConnectionsPerAddress", options.MaxConnectionsPerAddress, 1, 100_000);
        Range(errors, "MaxConnectionsPerCredential", options.MaxConnectionsPerCredential, 1, 10_000);
        Range(errors, "MaxSubscriptions", options.MaxSubscriptions, 1, 1_000);
        Range(errors, "MaxMessageBytes", options.MaxMessageBytes, 1024, 1024 * 1024);
        Range(errors, "MaxMessagesPerWindow", options.MaxMessagesPerWindow, 10, 10_000);
        Range(errors, "MaxEventBytes", options.MaxEventBytes, 4 * 1024, 1024 * 1024);
        Range(errors, "SendQueueMessages", options.SendQueueMessages, 10, 100_000);
        Range(errors, "SendQueueBytes", options.SendQueueBytes, 64 * 1024, 256 * 1024 * 1024);
        Range(errors, "KeepAliveInterval", options.KeepAliveInterval, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));
        Range(errors, "KeepAliveTimeout", options.KeepAliveTimeout, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));
        Range(errors, "RecheckInterval", options.RecheckInterval, TimeSpan.FromMinutes(1), TimeSpan.FromHours(24));
        Range(errors, "DispatchBatchSize", options.DispatchBatchSize, 1, 5_000);
        Range(errors, "RulesLoadTimeout", options.RulesLoadTimeout, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30));
        Range(errors, "MaxDispatchOutage", options.MaxDispatchOutage, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10));
        Range(errors, "MaxRoomSubscribers", options.MaxRoomSubscribers, 1, 100_000);
        Range(errors, "MaxPresenceMembers", options.MaxPresenceMembers, 1, options.MaxRoomSubscribers, "Realtime:MaxRoomSubscribers");
        Range(errors, "MaxPresenceStateBytes", options.MaxPresenceStateBytes, 64, 16 * 1024);
        Range(errors, "MaxBroadcastBytes", options.MaxBroadcastBytes, 256, options.MaxMessageBytes, "Realtime:MaxMessageBytes");
        Range(errors, "MaxRoomSendsPerWindow", options.MaxRoomSendsPerWindow, 1, options.MaxMessagesPerWindow, "Realtime:MaxMessagesPerWindow");
        Range(errors, "MaxRoomFramesPerSecond", options.MaxRoomFramesPerSecond, 100, 10_000_000);
        Range(errors, "ResumeWindow", options.ResumeWindow, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(15));
        Range(errors, "ResumeMaxScan", options.ResumeMaxScan, 1_000, 1_000_000);
        Range(errors, "ResumeMaxEvents", options.ResumeMaxEvents, 1, 10_000);
        Range(errors, "MaxConcurrentResumes", options.MaxConcurrentResumes, 1, 256);
        Range(errors, "ResumeQueueTimeout", options.ResumeQueueTimeout, TimeSpan.Zero, TimeSpan.FromSeconds(60));
        Range(errors, "ResumeTimeout", options.ResumeTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void Range(List<string> errors, string setting, int value, int min, int max, string? maxName = null)
    {
        if (value < min || value > max)
        {
            errors.Add($"The setting Realtime:{setting} must be between {min} and {maxName ?? max.ToString(System.Globalization.CultureInfo.InvariantCulture)}.");
        }
    }

    private static void Range(List<string> errors, string setting, TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value < min || value > max)
        {
            errors.Add($"The setting Realtime:{setting} must be between {min:c} and {max:c}.");
        }
    }
}
