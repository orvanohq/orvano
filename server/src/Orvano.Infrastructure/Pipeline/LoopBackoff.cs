namespace Orvano.Infrastructure.Pipeline;

/// <summary>
/// The wait between tries of a pipeline loop that met an unexpected error (spec 0008, "Errors in a loop"): the first wait,
/// then twice as long each time up to <see cref="Max"/>, so an error that lasts floods neither the log nor the database.
/// </summary>
internal sealed class LoopBackoff(TimeSpan first)
{
    /// <summary>The longest wait, unless the first wait is longer.</summary>
    public static readonly TimeSpan Max = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _first = first;
    private TimeSpan? _next;

    /// <summary>The wait before the next try.</summary>
    public TimeSpan Next()
    {
        var wait = _next ?? _first;
        var limit = _first > Max ? _first : Max;
        _next = wait * 2 > limit ? limit : wait * 2;
        return wait;
    }

    /// <summary>A round went well: the next error waits the first wait again.</summary>
    public void Reset() => _next = null;
}
