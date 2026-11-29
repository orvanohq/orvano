namespace Orvano.IntegrationTests;

/// <summary>
/// A clock that moves forward by a fixed step on every read, so two values that came from one read are equal and two
/// values from separate reads are not.
/// </summary>
public sealed class SteppingTimeProvider(DateTimeOffset start, TimeSpan step) : TimeProvider
{
    private long _reads;

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => start + (step * (Interlocked.Increment(ref _reads) - 1));
}
