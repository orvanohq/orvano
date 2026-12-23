using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.RateLimiting;
using Orvano.Modules.Auth.SignIn;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Security;

/// <summary>
/// The auth limits of spec 0026 ("Limit check"): fixed windows per key, counted in process memory, one table per limit.
/// A window starts at the key's first counted request and lasts the limit's window. The per address limit is checked
/// first; a request it refuses never counts per email. A refusal is <c>429</c> <c>auth.rate_limited</c> with
/// <c>Retry-After</c> to the refusing key's window end. No email is ever logged or tagged.
/// </summary>
internal sealed partial class AuthLimiter(
    IOptions<AuthOptions> options,
    SecuritySettingsCache settings,
    TimeProvider time,
    AuthMetrics metrics,
    ILogger<AuthLimiter> logger)
{
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, LimitTable> _tables = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _warned = new(StringComparer.Ordinal);

    /// <summary>
    /// Counts one request of a project against a per address limit and then, when an email is given, a per email limit.
    /// Answers <see langword="null"/> when it may go on, else the refusal to return. A request with no client address
    /// skips the per address limit.
    /// </summary>
    public async ValueTask<ProblemResult?> CheckAsync(ProjectId projectId, string addressLimit, string? emailLimit, IPAddress? address, string? email,
        CancellationToken cancellationToken)
    {
        if (!options.Value.Limits.Enabled)
        {
            return null;
        }

        var effective = await settings.GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        var project = projectId.ToString();
        var byAddress = effective.Limits[addressLimit];
        if (Count(project, addressLimit, byAddress.Max, byAddress.Window, address) is { } refusedByAddress)
        {
            return refusedByAddress;
        }

        if (emailLimit is null)
        {
            return null;
        }

        var byEmail = effective.Limits[emailLimit];
        return CountEmail(project, emailLimit, byEmail.Max, byEmail.Window, email ?? "");
    }

    /// <summary>Counts a project's per email limit alone, for a check that has already counted its address.</summary>
    public async ValueTask<ProblemResult?> CheckEmailAsync(ProjectId projectId, string emailLimit, string email, CancellationToken cancellationToken)
    {
        if (!options.Value.Limits.Enabled)
        {
            return null;
        }

        var effective = await settings.GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        var byEmail = effective.Limits[emailLimit];
        return CountEmail(projectId.ToString(), emailLimit, byEmail.Max, byEmail.Window, email);
    }

    /// <summary>The console's forgot password limits (spec 0026, AC-11): instance wide, no project.</summary>
    public ProblemResult? CheckInstance(IPAddress? address, string email)
    {
        var limits = options.Value.Limits;
        if (!limits.Enabled)
        {
            return null;
        }

        return Count("-", AuthLimitNames.AccountRecoveryPerIp, limits.AccountRecoveryPerIp.Max, limits.AccountRecoveryPerIp.Window, address)
            ?? CountEmail("-", AuthLimitNames.AccountRecoveryPerEmail, limits.AccountRecoveryPerEmail.Max, limits.AccountRecoveryPerEmail.Window, email);
    }

    /// <summary>
    /// Counts one console password attempt from this address (spec 0101, AC-8), whatever email it names, and answers how
    /// long to wait when the address is over <c>Auth:SignIn:MaxFailuresPerAddress</c>. An attempt that turns out good is
    /// given back with <see cref="ReturnConsoleAttempt"/>, so only failures add up. Not one of the limits
    /// <c>Auth:Limits:Enabled</c> turns off.
    /// </summary>
    public TimeSpan? TakeConsoleAttempt(IPAddress? address)
    {
        var settings = options.Value.SignIn;
        if (Take(ConsoleSignIn, ConsoleKey(address), settings.MaxFailuresPerAddress, settings.FailureWindow) is not { } seconds)
        {
            return null;
        }

        metrics.LimitRefused(ConsoleSignIn);
        if (ShouldWarn($"refused:{ConsoleSignIn}"))
        {
            LogRefused(logger, ConsoleSignIn, "-", CallerKeys.ForAddress(address));
        }

        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Gives back an attempt <see cref="TakeConsoleAttempt"/> counted that was not a failure.</summary>
    public void ReturnConsoleAttempt(IPAddress? address)
    {
        if (_tables.TryGetValue(ConsoleSignIn, out var table) && table.Find(ConsoleKey(address)) is { } counter)
        {
            lock (counter)
            {
                counter.Used = Math.Max(0, counter.Used - 1);
            }
        }
    }

    private const string ConsoleSignIn = "console_sign_in_per_ip";

    private string ConsoleKey(IPAddress? address) =>
        Key("-", CallerKeys.ForAddress(address), options.Value.SignIn.MaxFailuresPerAddress, options.Value.SignIn.FailureWindow);

    /// <summary>Removes every key whose window has ended. The sweep service calls it every minute.</summary>
    public int Sweep()
    {
        var now = time.GetUtcNow();
        var removed = 0;
        foreach (var table in _tables.Values)
        {
            removed += table.Sweep(now);
        }

        foreach (var (key, at) in _warned)
        {
            if (now - at >= WarningInterval)
            {
                _warned.TryRemove(new KeyValuePair<string, DateTimeOffset>(key, at));
            }
        }

        return removed;
    }

    /// <summary>The keys a limit tracks now (tests).</summary>
    internal int Tracked(string limit) => _tables.TryGetValue(limit, out var table) ? table.Count : 0;

    private ProblemResult? Count(string project, string limit, int max, TimeSpan window, IPAddress? address)
    {
        if (address is null)
        {
            if (ShouldWarn("no_address"))
            {
                LogNoAddress(logger);
            }

            return null;
        }

        var subject = CallerKeys.ForAddress(address);
        if (Take(limit, Key(project, subject, max, window), max, window) is not { } retryAfter)
        {
            return null;
        }

        metrics.LimitRefused(limit);
        if (ShouldWarn($"refused:{limit}:{project}"))
        {
            LogRefused(logger, limit, project, subject);
        }

        return Refusal(limit, "from this address", retryAfter);
    }

    private ProblemResult? CountEmail(string project, string limit, int max, TimeSpan window, string email)
    {
        if (Take(limit, Key(project, "email:" + SignInThrottle.KeyFor(email), max, window), max, window) is not { } retryAfter)
        {
            return null;
        }

        metrics.LimitRefused(limit);
        if (ShouldWarn($"refused:{limit}:{project}"))
        {
            LogRefusedForEmail(logger, limit, project);
        }

        return Refusal(limit, "for this email", retryAfter);
    }

    private static string Key(string project, string subject, int max, TimeSpan window) =>
        string.Create(CultureInfo.InvariantCulture, $"{project}:{subject}:{max}:{(long)window.TotalSeconds}");

    // Counts one request; answers the seconds to wait when the key is over its limit.
    private int? Take(string limit, string key, int max, TimeSpan window)
    {
        var table = _tables.GetOrAdd(limit, static _ => new LimitTable());
        while (true)
        {
            var now = time.GetUtcNow();
            var counter = table.Find(key) ?? AddKey(table, limit, key, now);
            lock (counter)
            {
                if (counter.Removed)
                {
                    // A sweep or an eviction took it out between the lookup and the lock: count on a fresh one.
                    continue;
                }

                if (now >= counter.Ends)
                {
                    counter.Ends = now + window;
                    counter.Used = 0;
                }

                if (counter.Used < max)
                {
                    counter.Used++;
                    return null;
                }

                return Math.Max(1, (int)Math.Ceiling((counter.Ends - now).TotalSeconds));
            }
        }
    }

    private Counter AddKey(LimitTable table, string limit, string key, DateTimeOffset now)
    {
        var evicted = table.Add(key, options.Value.Limits.MaxTrackedKeys, now, out var counter);
        if (evicted)
        {
            metrics.LimitEvicted(limit);
            if (ShouldWarn($"evicted:{limit}"))
            {
                LogEvicted(logger, limit, options.Value.Limits.MaxTrackedKeys);
            }
        }

        return counter;
    }

    private bool ShouldWarn(string key)
    {
        var now = time.GetUtcNow();
        while (true)
        {
            if (_warned.TryGetValue(key, out var last))
            {
                if (now - last < WarningInterval)
                {
                    return false;
                }

                if (_warned.TryUpdate(key, now, last))
                {
                    return true;
                }
            }
            else if (_warned.TryAdd(key, now))
            {
                return true;
            }
        }
    }

    private static ProblemResult Refusal(string limit, string scope, int retryAfter)
    {
        var seconds = retryAfter.ToString(CultureInfo.InvariantCulture);
        return AuthErrors.RateLimited.Problem($"Too many {What(limit)} {scope}. Try again in {seconds} seconds.").WithHeader("Retry-After", seconds);
    }

    private static string What(string limit) => limit switch
    {
        AuthLimitNames.SignInPerIp => "sign in attempts",
        AuthLimitNames.SignUpPerIp or AuthLimitNames.SignUpPerEmail => "sign ups",
        AuthLimitNames.EmailPerIp or AuthLimitNames.EmailPerEmail => "sign in emails",
        AuthLimitNames.PasscodePerEmail => "passcode attempts",
        AuthLimitNames.OAuthStartPerIp => "Google or Apple sign ins started",
        AuthLimitNames.AccountRecoveryPerIp or AuthLimitNames.AccountRecoveryPerEmail => "password reset emails",
        _ => "attempts",
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The auth limit {Limit} refused requests of the project {ProjectId} from {Address}")]
    private static partial void LogRefused(ILogger logger, string limit, string projectId, string address);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The auth limit {Limit} refused requests of the project {ProjectId} for an email")]
    private static partial void LogRefusedForEmail(ILogger logger, string limit, string projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The auth limit {Limit} tracks {MaxKeys} keys and evicted the earliest ending one; raise Auth:Limits:MaxTrackedKeys if this repeats")]
    private static partial void LogEvicted(ILogger logger, string limit, int maxKeys);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An auth request has no client address, so the per address limits skip it; check the forwarded headers setup")]
    private static partial void LogNoAddress(ILogger logger);

    /// <summary>One key's window. Read and changed only under its own lock.</summary>
    private sealed class Counter
    {
        public DateTimeOffset Ends;
        public int Used;
        public bool Removed;
    }

    /// <summary>The keys of one limit, capped: a new key past the cap sweeps ended windows, then evicts the earliest ending key.</summary>
    private sealed class LimitTable
    {
        private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);
        private readonly Lock _addLock = new();

        public int Count => _counters.Count;

        public Counter? Find(string key) => _counters.TryGetValue(key, out var counter) ? counter : null;

        /// <summary>Adds the key (or finds it, when another request just added it). Answers whether a key was evicted to make room.</summary>
        public bool Add(string key, int maxKeys, DateTimeOffset now, out Counter counter)
        {
            lock (_addLock)
            {
                if (_counters.TryGetValue(key, out var existing))
                {
                    counter = existing;
                    return false;
                }

                var evicted = false;
                if (_counters.Count >= maxKeys)
                {
                    Sweep(now);
                    if (_counters.Count >= maxKeys)
                    {
                        evicted = EvictEarliest();
                    }
                }

                // A new counter's window has already "ended", so its first request starts one.
                counter = new Counter { Ends = DateTimeOffset.MinValue };
                _counters[key] = counter;
                return evicted;
            }
        }

        public int Sweep(DateTimeOffset now)
        {
            var removed = 0;
            foreach (var (key, counter) in _counters)
            {
                lock (counter)
                {
                    if (counter.Removed || counter.Ends > now)
                    {
                        continue;
                    }

                    counter.Removed = true;
                }

                if (_counters.TryRemove(new KeyValuePair<string, Counter>(key, counter)))
                {
                    removed++;
                }
            }

            return removed;
        }

        private bool EvictEarliest()
        {
            string? earliestKey = null;
            Counter? earliest = null;
            var earliestEnd = DateTimeOffset.MaxValue;
            foreach (var (key, counter) in _counters)
            {
                lock (counter)
                {
                    if (!counter.Removed && counter.Ends < earliestEnd)
                    {
                        earliestEnd = counter.Ends;
                        earliestKey = key;
                        earliest = counter;
                    }
                }
            }

            if (earliest is null || earliestKey is null)
            {
                return false;
            }

            lock (earliest)
            {
                earliest.Removed = true;
            }

            return _counters.TryRemove(new KeyValuePair<string, Counter>(earliestKey, earliest));
        }
    }
}

/// <summary>Sweeps ended auth limit windows every minute (spec 0026, "Counters"), so idle keys do not pile up.</summary>
internal sealed class AuthLimitSweepService(AuthLimiter limiter, TimeProvider time) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                limiter.Sweep();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }
}
