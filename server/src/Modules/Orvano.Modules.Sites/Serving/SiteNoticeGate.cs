using System.Collections.Concurrent;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Serving;

/// <summary>
/// The serving notices of spec 0082 (AC-10 dropped cookies, AC-11 reserved env names): counted per site in this process and
/// written as at most one <c>sites</c> warn entry per site a minute, names only, never a value.
/// </summary>
internal sealed class SiteNoticeGate(ITenantLog tenantLog, TimeProvider time)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary>The most sites tracked at once; past it the idle ones are forgotten.</summary>
    public const int MaxSites = 10_000;

    /// <summary>The most names one notice keeps.</summary>
    public const int MaxNames = 20;

    private readonly ConcurrentDictionary<SiteId, Pending> _sites = new();

    public void CookiesDropped(ProjectId projectId, SiteId siteId, string site, int count) => Note(projectId, siteId, site, count, []);

    public void ReservedLeftOut(ProjectId projectId, SiteId siteId, string site, IReadOnlyCollection<string> names) => Note(projectId, siteId, site, 0, names);

    private void Note(ProjectId projectId, SiteId siteId, string site, int cookies, IReadOnlyCollection<string> names)
    {
        var now = time.GetUtcNow();
        if (_sites.Count >= MaxSites)
        {
            foreach (var (key, value) in _sites)
            {
                if (now - value.LastSent > Window)
                {
                    _sites.TryRemove(key, out _);
                }
            }
        }

        var pending = _sites.GetOrAdd(siteId, _ => new Pending());
        TenantLogEntry? entry = null;
        lock (pending)
        {
            pending.Cookies += cookies;
            foreach (var name in names)
            {
                if (pending.Names.Count < MaxNames)
                {
                    pending.Names.Add(name);
                }
            }

            if (now - pending.LastSent >= Window)
            {
                entry = TenantLogEntry.SiteServingNotice(projectId, now, site, pending.Cookies, [.. pending.Names]);
                pending.LastSent = now;
                pending.Cookies = 0;
                pending.Names.Clear();
            }
        }

        if (entry is not null)
        {
            tenantLog.Write(entry);
        }
    }

    private sealed class Pending
    {
        public DateTimeOffset LastSent { get; set; } = DateTimeOffset.MinValue;

        public long Cookies { get; set; }

        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);
    }
}
