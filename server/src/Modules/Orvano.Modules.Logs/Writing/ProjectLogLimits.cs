using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Logs.Writing;

/// <summary>
/// The per project and per process limits of spec 0065, AC-9, in memory: per project a fixed one minute window with an
/// <c>api</c> share (with a guest sub share) and a <c>functions</c> share, a UTC day cap, and across all projects a
/// minute cap. It also counts what each project lost, for its notice. Counters restart with the process, and a project's
/// counters are forgotten after <see cref="IdleAfter"/> without an entry, once no day count is left in them: the day's
/// count stays until the UTC day is over.
/// </summary>
internal sealed class ProjectLogLimits(IOptions<LogsOptions> options)
{
    /// <summary>How long a project's counters live without an entry, once its day count is zero.</summary>
    public static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(10);

    /// <summary>How often a notice may name day limit drops.</summary>
    public static readonly TimeSpan DayNoticeInterval = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<ProjectId, ProjectWindow> _projects = new();
    private readonly Lock _processLock = new();
    private long _processMinute = long.MinValue;
    private int _processCount;

    /// <summary>The number of projects with live counters, for tests.</summary>
    public int TrackedProjects => _projects.Count;

    /// <summary>Whether <paramref name="entry"/> fits; otherwise the drop reason, counted for the project's notice.</summary>
    public string? Admit(TenantLogEntry entry, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Service == TenantLogService.Logs)
        {
            return null;
        }

        var limits = options.Value.Limits;
        var window = _projects.GetOrAdd(entry.ProjectId, _ => new ProjectWindow());
        lock (window)
        {
            window.Roll(now);
            window.LastSeen = now;
            if (window.DayCount >= limits.PerDay)
            {
                window.Drops.Day++;
                return DropReasons.DayLimit;
            }

            var guest = entry.Service == TenantLogService.Api && entry.ActorType is null or ActorType.Anonymous;
            if (entry.Service == TenantLogService.Api)
            {
                if (window.Api >= limits.ApiPerMinute)
                {
                    window.Drops.Api++;
                    return DropReasons.ApiLimit;
                }

                if (guest && window.Guest >= limits.GuestPerMinute)
                {
                    window.Drops.Guest++;
                    return DropReasons.GuestLimit;
                }
            }
            else if (window.Functions >= limits.FunctionsPerMinute)
            {
                window.Drops.Functions++;
                return DropReasons.FunctionsLimit;
            }

            if (!TakeProcess(now, limits.ProcessPerMinute))
            {
                window.Drops.Process++;
                return DropReasons.ProcessLimit;
            }

            window.DayCount++;
            if (entry.Service == TenantLogService.Api)
            {
                window.Api++;
                if (guest)
                {
                    window.Guest++;
                }
            }
            else
            {
                window.Functions++;
            }

            return null;
        }
    }

    /// <summary>Counts an entry the buffer refused because it was full.</summary>
    public void CountBufferFull(ProjectId projectId, DateTimeOffset now) => Count(projectId, now, drops => drops.BufferFull++);

    /// <summary>Counts one request answered <c>429</c> <c>rate_limit.exceeded</c>.</summary>
    public void CountRateLimited(ProjectId projectId, DateTimeOffset now) => Count(projectId, now, drops => drops.RateLimited++);

    /// <summary>
    /// The notices due at <paramref name="now"/>: one per project whose minute window closed with drops, at most one a
    /// minute, and while the project is past its daily limit at most one an hour. Also forgets idle projects.
    /// </summary>
    public IReadOnlyList<(TenantLogEntry Notice, TenantLogDrops Drops)> CollectNotices(DateTimeOffset now)
    {
        var limits = options.Value.Limits;
        var notices = new List<(TenantLogEntry, TenantLogDrops)>();
        foreach (var (projectId, window) in _projects)
        {
            lock (window)
            {
                window.Roll(now);
                if (window.Pending.Any)
                {
                    var dayHeld = window.Pending.Day > 0 && window.LastDayNotice is { } last && now - last < DayNoticeInterval;
                    if (!dayHeld)
                    {
                        var drops = window.Pending.ToDrops();
                        notices.Add((TenantLogEntry.DropNotice(projectId, window.PendingAt, drops, limits.ApiPerMinute, limits.GuestPerMinute,
                            limits.FunctionsPerMinute, limits.PerDay), drops));
                        if (window.Pending.Day > 0)
                        {
                            window.LastDayNotice = now;
                        }

                        window.Pending = new DropCounts();
                    }
                }

                if (window.DayCount == 0 && !window.Pending.Any && !window.Drops.Any && now - window.LastSeen > IdleAfter)
                {
                    _projects.TryRemove(new KeyValuePair<ProjectId, ProjectWindow>(projectId, window));
                }
            }
        }

        return notices;
    }

    /// <summary>Puts a notice's counts back when the buffer could not take it, so the next one names them.</summary>
    public void Restore(ProjectId projectId, TenantLogDrops drops, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(drops);
        var window = _projects.GetOrAdd(projectId, _ => new ProjectWindow());
        lock (window)
        {
            window.Restore(drops, at);
        }
    }

    private void Count(ProjectId projectId, DateTimeOffset now, Action<DropCounts> count)
    {
        var window = _projects.GetOrAdd(projectId, _ => new ProjectWindow());
        lock (window)
        {
            window.Roll(now);
            window.LastSeen = now;
            count(window.Drops);
        }
    }

    private bool TakeProcess(DateTimeOffset now, int max)
    {
        var minute = MinuteOf(now);
        lock (_processLock)
        {
            if (minute != _processMinute)
            {
                _processMinute = minute;
                _processCount = 0;
            }

            if (_processCount >= max)
            {
                return false;
            }

            _processCount++;
            return true;
        }
    }

    private static long MinuteOf(DateTimeOffset time) => time.ToUnixTimeSeconds() / 60;

    private sealed class ProjectWindow
    {
        private long _minute = long.MinValue;
        private int _day = int.MinValue;

        public int Api { get; set; }

        public int Guest { get; set; }

        public int Functions { get; set; }

        public int DayCount { get; set; }

        public DateTimeOffset LastSeen { get; set; }

        public DateTimeOffset? LastDayNotice { get; set; }

        /// <summary>What the current minute lost so far.</summary>
        public DropCounts Drops { get; private set; } = new();

        /// <summary>What closed minutes lost and no notice has named yet.</summary>
        public DropCounts Pending { get; set; } = new();

        /// <summary>When the latest closed window with drops ended: the notice's time.</summary>
        public DateTimeOffset PendingAt { get; private set; }

        /// <summary>Takes back a notice nobody got: its counts, its time, and its place in the day notices' hour.</summary>
        public void Restore(TenantLogDrops drops, DateTimeOffset at)
        {
            Pending.Add(drops);
            PendingAt = at > PendingAt ? at : PendingAt;
            if (drops.Day > 0)
            {
                LastDayNotice = null;
            }
        }

        public void Roll(DateTimeOffset now)
        {
            var minute = MinuteOf(now);
            if (minute != _minute)
            {
                if (Drops.Any && _minute != long.MinValue)
                {
                    Pending.Add(Drops.ToDrops());
                    PendingAt = DateTimeOffset.FromUnixTimeSeconds((_minute + 1) * 60);
                }

                Drops = new DropCounts();
                _minute = minute;
                Api = 0;
                Guest = 0;
                Functions = 0;
            }

            var day = (int)(now.ToUnixTimeSeconds() / 86_400);
            if (day != _day)
            {
                _day = day;
                DayCount = 0;
            }
        }
    }

    private sealed class DropCounts
    {
        public long Api { get; set; }

        public long Guest { get; set; }

        public long Functions { get; set; }

        public long Day { get; set; }

        public long Process { get; set; }

        public long BufferFull { get; set; }

        public long RateLimited { get; set; }

        public bool Any => Api + Guest + Functions + Day + Process + BufferFull + RateLimited > 0;

        public TenantLogDrops ToDrops() => new(Api, Guest, Functions, Day, Process, BufferFull, RateLimited);

        public void Add(TenantLogDrops drops)
        {
            Api += drops.Api;
            Guest += drops.Guest;
            Functions += drops.Functions;
            Day += drops.Day;
            Process += drops.Process;
            BufferFull += drops.BufferFull;
            RateLimited += drops.RateLimited;
        }
    }
}
