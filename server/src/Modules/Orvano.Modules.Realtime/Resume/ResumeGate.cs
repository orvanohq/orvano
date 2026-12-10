using Microsoft.Extensions.Options;

namespace Orvano.Modules.Realtime.Resume;

/// <summary>The replay slots of one process (spec 0046, AC-8): at most <c>Realtime:MaxConcurrentResumes</c> at once.</summary>
internal sealed class ResumeGate(IOptions<RealtimeOptions> options) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(options.Value.MaxConcurrentResumes, options.Value.MaxConcurrentResumes);

    /// <summary>Waits up to <c>ResumeQueueTimeout</c> for a slot; false when none came. A true answer must be released.</summary>
    public Task<bool> TryEnterAsync(CancellationToken cancellationToken) =>
        _slots.WaitAsync(options.Value.ResumeQueueTimeout, cancellationToken);

    public void Release() => _slots.Release();

    public void Dispose() => _slots.Dispose();
}
