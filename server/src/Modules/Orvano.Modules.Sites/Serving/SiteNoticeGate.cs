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
                // Checked and removed under its lock, so a site that is writing its notice stays.
                lock (value)
                {
                    if (now - value.LastSent > Window)
                    {
                        value.Removed = true;
                        _sites.TryRemove(new KeyValuePair<SiteId, Pending>(key, value));
                    }
                }
            }
        }

        TenantLogEntry? entry = null;
        while (true)
        {
            var pending = _sites.GetOrAdd(siteId, _ => new Pending());
            lock (pending)
            {
                if (pending.Removed)
                {
                    continue;
                }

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

                break;
            }
        }

        if (entry is not null)
        {
            tenantLog.Write(entry);
        }
    }

    private sealed class Pending
    {
        /// <summary>Taken out of the map; whoever still holds it gets the site's new one.</summary>
        public bool Removed { get; set; }

        public DateTimeOffset LastSent { get; set; } = DateTimeOffset.MinValue;

        public long Cookies { get; set; }

        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);
    }
}
