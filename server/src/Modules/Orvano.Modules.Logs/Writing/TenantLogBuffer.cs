using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Logs.Writing;

/// <summary>
/// The one bounded buffer per process behind <see cref="ITenantLog"/> (spec 0065, AC-8, AC-9): <see cref="Write"/> checks
/// the project's limits and offers the entry without waiting; a full buffer drops it. The writer drains it.
/// </summary>
internal sealed class TenantLogBuffer : ITenantLog
{
    private readonly Channel<TenantLogEntry> _channel;
    private readonly ProjectLogLimits _limits;
    private readonly LogsMetrics _metrics;
    private readonly TimeProvider _time;

    public TenantLogBuffer(IOptions<LogsOptions> options, ProjectLogLimits limits, LogsMetrics metrics, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(metrics);
        _channel = Channel.CreateBounded<TenantLogEntry>(new BoundedChannelOptions(options.Value.Buffer.Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
        });
        _limits = limits;
        _metrics = metrics;
        _time = time;
        metrics.Meter.CreateObservableGauge("orvano.logs.buffer.depth", () => _channel.Reader.Count, description: "Tenant log entries waiting in this process's buffer.");
    }

    /// <summary>How many entries wait.</summary>
    public int Depth => _channel.Reader.Count;

    internal ChannelReader<TenantLogEntry> Reader => _channel.Reader;

    /// <inheritdoc />
    public void Write(TenantLogEntry entry)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(entry);
            var now = _time.GetUtcNow();
            if (_limits.Admit(entry, now) is { } reason)
            {
                _metrics.Dropped(entry.Service, reason);
                return;
            }

            if (!_channel.Writer.TryWrite(entry))
            {
                _limits.CountBufferFull(entry.ProjectId, now);
                _metrics.Dropped(entry.Service, DropReasons.BufferFull);
            }
        }
#pragma warning disable CA1031 // Writing a log entry never throws into a request (AC-8).
        catch (Exception)
#pragma warning restore CA1031
        {
            // Nothing to do: a lost entry is better than a failed request.
        }
    }

    /// <inheritdoc />
    public void CountRateLimited(ProjectId projectId) => _limits.CountRateLimited(projectId, _time.GetUtcNow());

    /// <summary>Offers the notices due now; a notice the buffer cannot take is put back for the next one (AC-9).</summary>
    public void OfferNotices()
    {
        foreach (var (notice, drops) in _limits.CollectNotices(_time.GetUtcNow()))
        {
            if (!_channel.Writer.TryWrite(notice))
            {
                _limits.Restore(notice.ProjectId, drops, notice.At);
            }
        }
    }
}
