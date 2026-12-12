namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// The <c>Ai:OAuth</c> settings (spec 0063, "Configuration required"), checked at startup with the other <c>Ai</c>
/// settings. The loopback rule for <see cref="AllowLocalClientMetadata"/> needs <c>Api:PublicUrl</c>, so
/// <see cref="OAuthPublicUrlValidator"/> checks it.
/// </summary>
internal sealed class OAuthOptions
{
    /// <summary>Whether the OAuth server answers; off, or with <c>Ai:Mcp:Enabled</c> off, its routes answer <c>404</c>. Default on.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long a started sign in waits for a person: 2 to 30 minutes, default 10 minutes.</summary>
    public TimeSpan RequestLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long an approved code may be exchanged: 10 seconds to 10 minutes and below <see cref="RequestLifetime"/>, default 60 seconds.</summary>
    public TimeSpan CodeLifetime { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Pending sign ins one client address may hold: 1 to 1,000 and at most <see cref="MaxPending"/>, default 10.</summary>
    public int MaxPendingPerAddress { get; set; } = 10;

    /// <summary>Pending sign ins the instance holds before the oldest goes: 10 to 100,000, default 1,000.</summary>
    public int MaxPending { get; set; } = 1_000;

    /// <summary>The <c>Ai:OAuth:Registrations</c> settings.</summary>
    public OAuthRegistrationOptions Registrations { get; set; } = new();

    /// <summary>The <c>Ai:OAuth:Clients</c> settings.</summary>
    public OAuthClientOptions Clients { get; set; } = new();

    /// <summary>Client metadata document fetches one client address may cause per hour: 1 to 10,000, default 20.</summary>
    public int MetadataFetchesPerAddressPerHour { get; set; } = 20;

    /// <summary>Client metadata document fetches running at once in one process: 1 to 64, default 4.</summary>
    public int MaxConcurrentFetches { get; set; } = 4;

    /// <summary>How long a client that never got a token is kept: 1 hour to 30 days, default 1 day.</summary>
    public TimeSpan UnusedClientLifetime { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How long a client nobody used is kept: 31 to 3,650 days, default 90 days.</summary>
    public TimeSpan KeepIdleClients { get; set; } = TimeSpan.FromDays(90);

    /// <summary>How long a fetched client metadata document is reused: 1 minute to 24 hours, default 1 hour.</summary>
    public TimeSpan MetadataCacheLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long a client metadata document fetch may take: 1 to 30 seconds, default 5 seconds.</summary>
    public TimeSpan MetadataTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether an <c>http://</c> client ID is a metadata document URL, and a fetch may reach loopback and private
    /// addresses. Only for a loopback <c>Api:PublicUrl</c> (development and tests). Default off.
    /// </summary>
    public bool AllowLocalClientMetadata { get; set; }

    /// <summary>The setting errors, empty when every value is in range.</summary>
    public static IEnumerable<string> Check(OAuthOptions o)
    {
        ArgumentNullException.ThrowIfNull(o);
        if (o.RequestLifetime < TimeSpan.FromMinutes(2) || o.RequestLifetime > TimeSpan.FromMinutes(30))
        {
            yield return "The setting Ai:OAuth:RequestLifetime must be between 00:02:00 and 00:30:00.";
        }

        if (o.CodeLifetime < TimeSpan.FromSeconds(10) || o.CodeLifetime > TimeSpan.FromMinutes(10) || o.CodeLifetime >= o.RequestLifetime)
        {
            yield return "The setting Ai:OAuth:CodeLifetime must be between 00:00:10 and 00:10:00, and below Ai:OAuth:RequestLifetime.";
        }

        if (o.MaxPending is < 10 or > 100_000)
        {
            yield return "The setting Ai:OAuth:MaxPending must be between 10 and 100000.";
        }

        if (o.MaxPendingPerAddress < 1 || o.MaxPendingPerAddress > 1_000 || o.MaxPendingPerAddress > o.MaxPending)
        {
            yield return "The setting Ai:OAuth:MaxPendingPerAddress must be between 1 and 1000, and at most Ai:OAuth:MaxPending.";
        }

        if (o.Registrations.MaxPerAddressPerHour is < 1 or > 10_000)
        {
            yield return "The setting Ai:OAuth:Registrations:MaxPerAddressPerHour must be between 1 and 10000.";
        }

        if (o.Clients.MaxUnused is < 100 or > 1_000_000)
        {
            yield return "The setting Ai:OAuth:Clients:MaxUnused must be between 100 and 1000000.";
        }

        if (o.MetadataFetchesPerAddressPerHour is < 1 or > 10_000)
        {
            yield return "The setting Ai:OAuth:MetadataFetchesPerAddressPerHour must be between 1 and 10000.";
        }

        if (o.MaxConcurrentFetches is < 1 or > 64)
        {
            yield return "The setting Ai:OAuth:MaxConcurrentFetches must be between 1 and 64.";
        }

        if (o.UnusedClientLifetime < TimeSpan.FromHours(1) || o.UnusedClientLifetime > TimeSpan.FromDays(30))
        {
            yield return "The setting Ai:OAuth:UnusedClientLifetime must be between 01:00:00 and 30.00:00:00.";
        }

        if (o.KeepIdleClients < TimeSpan.FromDays(31) || o.KeepIdleClients > TimeSpan.FromDays(3_650))
        {
            yield return "The setting Ai:OAuth:KeepIdleClients must be between 31.00:00:00 and 3650.00:00:00.";
        }

        if (o.MetadataCacheLifetime < TimeSpan.FromMinutes(1) || o.MetadataCacheLifetime > TimeSpan.FromHours(24))
        {
            yield return "The setting Ai:OAuth:MetadataCacheLifetime must be between 00:01:00 and 1.00:00:00.";
        }

        if (o.MetadataTimeout < TimeSpan.FromSeconds(1) || o.MetadataTimeout > TimeSpan.FromSeconds(30))
        {
            yield return "The setting Ai:OAuth:MetadataTimeout must be between 00:00:01 and 00:00:30.";
        }
    }
}

/// <summary>The <c>Ai:OAuth:Registrations</c> settings.</summary>
internal sealed class OAuthRegistrationOptions
{
    /// <summary>Clients one address may register per rolling hour: 1 to 10,000, default 20.</summary>
    public int MaxPerAddressPerHour { get; set; } = 20;
}

/// <summary>The <c>Ai:OAuth:Clients</c> settings.</summary>
internal sealed class OAuthClientOptions
{
    /// <summary>Clients of either kind that never got a token the instance holds: 100 to 1,000,000, default 10,000.</summary>
    public int MaxUnused { get; set; } = 10_000;
}
