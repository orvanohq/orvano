using System.Text;
using Microsoft.Extensions.Options;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// The site instances' output and lifecycle lines (spec 0082, AC-12), until <c>orvano</c> drains them: at most
/// <c>Sandbox:SiteLogBufferLines</c> in all and <c>Sandbox:SiteLogLinesPerProject</c> per project; past either the
/// project's oldest line goes and is counted. Never logged by the executor.
/// </summary>
internal sealed class SiteLogBuffer(IOptions<ExecutorSettings> options, TimeProvider time, Naming naming)
{
    private readonly Lock _gate = new();
    private readonly LinkedList<SandboxSiteLogLine> _lines = [];
    private readonly Dictionary<string, int> _perProject = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _dropped = new(StringComparer.Ordinal);

    /// <summary>Lines held now.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _lines.Count;
            }
        }
    }

    /// <summary>Adds a line the instance wrote.</summary>
    public void Output(RunContainer container, RunLogLine line) =>
        Add(new SandboxSiteLogLine(line.At, container.ProjectId, container.Key ?? "", naming.SandboxId(container.Name), line.Stream, line.Text));

    /// <summary>Adds <c>instance &lt;id&gt; started in &lt;ms&gt; ms</c>.</summary>
    public void Started(RunContainer container, long milliseconds)
    {
        var id = naming.SandboxId(container.Name);
        Add(new SandboxSiteLogLine(time.GetUtcNow(), container.ProjectId, container.Key ?? "", id, "started", $"instance {id} started in {milliseconds} ms"));
    }

    /// <summary>Adds <c>instance &lt;id&gt; stopped: &lt;reason&gt;</c>.</summary>
    public void Stopped(RunContainer container, string reason)
    {
        var id = naming.SandboxId(container.Name);
        Add(new SandboxSiteLogLine(time.GetUtcNow(), container.ProjectId, container.Key ?? "", id, "stopped", $"instance {id} stopped: {reason}", reason));
    }

    /// <summary>Takes up to <paramref name="max"/> lines, oldest first, and the drop counts since the last drain.</summary>
    public SandboxSiteLogs Drain(int max)
    {
        lock (_gate)
        {
            var taken = new List<SandboxSiteLogLine>(Math.Min(max, _lines.Count));
            while (taken.Count < max && _lines.First is { } first)
            {
                _lines.RemoveFirst();
                Uncount(first.Value.ProjectId);
                taken.Add(first.Value);
            }

            var dropped = _dropped.Select(d => new SandboxSiteLogDrop(d.Key, d.Value)).ToList();
            _dropped.Clear();
            return new SandboxSiteLogs(taken, dropped);
        }
    }

    private void Add(SandboxSiteLogLine line)
    {
        var s = options.Value.Sandbox;
        line = line with { Line = Cut(line.Line, s.MaxLogLineBytes) };
        lock (_gate)
        {
            if (_perProject.GetValueOrDefault(line.ProjectId) >= s.SiteLogLinesPerProject)
            {
                DropOldest(line.ProjectId);
            }
            else if (_lines.Count >= s.SiteLogBufferLines && _lines.First is { } oldest)
            {
                DropOldest(oldest.Value.ProjectId);
            }

            _lines.AddLast(line);
            _perProject[line.ProjectId] = _perProject.GetValueOrDefault(line.ProjectId) + 1;
        }
    }

    private void DropOldest(string projectId)
    {
        for (var node = _lines.First; node is not null; node = node.Next)
        {
            if (node.Value.ProjectId == projectId)
            {
                _lines.Remove(node);
                Uncount(projectId);
                _dropped[projectId] = _dropped.GetValueOrDefault(projectId) + 1;
                return;
            }
        }
    }

    private void Uncount(string projectId)
    {
        if (_perProject.TryGetValue(projectId, out var n) && n > 1)
        {
            _perProject[projectId] = n - 1;
        }
        else
        {
            _perProject.Remove(projectId);
        }
    }

    private static string Cut(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        var end = maxBytes;
        while (end > 0 && (bytes[end] & 0xC0) == 0x80)
        {
            end--;
        }

        return Encoding.UTF8.GetString(bytes, 0, end);
    }
}
