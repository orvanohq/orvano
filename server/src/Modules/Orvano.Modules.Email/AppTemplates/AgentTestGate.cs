using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.AppTemplates;

/// <summary>
/// The hourly cap on an agent token's template test sends (spec 0067, AC-7): <c>Email:Templates:AgentTestsPerHour</c> per
/// token, a fixed hour in this process's memory, so an agent cannot flood its issuer's inbox with mail it wrote.
/// </summary>
internal sealed class AgentTestGate(IOptions<EmailOptions> options)
{
    private readonly ConcurrentDictionary<AgentTokenId, Window> _tokens = new();

    /// <summary>Counts one real test send, never a dry run; null when it fits, else the seconds until the token's hour ends.</summary>
    public int? Count(AgentTokenId token, DateTimeOffset now)
    {
        var hour = now.ToUnixTimeSeconds() / 3600;
        var window = _tokens.GetOrAdd(token, _ => new Window());
        lock (window)
        {
            if (window.Hour != hour)
            {
                window.Hour = hour;
                window.Count = 0;
            }

            if (window.Count >= options.Value.Templates.AgentTestsPerHour)
            {
                return (int)Math.Max(1, ((hour + 1) * 3600) - now.ToUnixTimeSeconds());
            }

            window.Count++;
        }

        if (_tokens.Count > 10_000)
        {
            foreach (var (stale, old) in _tokens)
            {
                if (old.Hour < hour)
                {
                    _tokens.TryRemove(new KeyValuePair<AgentTokenId, Window>(stale, old));
                }
            }
        }

        return null;
    }

    private sealed class Window
    {
        public long Hour { get; set; }

        public int Count { get; set; }
    }
}
