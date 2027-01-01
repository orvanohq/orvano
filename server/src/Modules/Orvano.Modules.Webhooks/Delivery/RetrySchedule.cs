using System.Security.Cryptography;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// The retry table (spec 0058, AC-1): the waits after automatic tries 1 to 7, each times a jitter factor, never past
/// the message's <c>created_at</c> plus <see cref="Window"/>. Automatic try <see cref="AutomaticTries"/> is the last.
/// Fixed in code; moving it needs a spec change.
/// </summary>
internal static class RetrySchedule
{
    /// <summary>The waits after automatic tries 1 to 7.</summary>
    public static IReadOnlyList<TimeSpan> Waits { get; } =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2),
        TimeSpan.FromHours(6),
        TimeSpan.FromHours(15),
    ];

    /// <summary>How many automatic tries one message gets.</summary>
    public const int AutomaticTries = 8;

    /// <summary>How long after its creation a message may still be tried automatically.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>The lowest and highest jitter factor.</summary>
    public const double MinJitter = 0.9;

    public const double MaxJitter = 1.1;

    /// <summary>
    /// When the next automatic try is due after automatic try <paramref name="number"/> failed at <paramref name="now"/>,
    /// or null when that was the last: by its number, or because the message's <see cref="Window"/> is over.
    /// </summary>
    public static DateTimeOffset? NextAttempt(int number, DateTimeOffset createdAt, DateTimeOffset now, double jitter)
    {
        var last = createdAt + Window;
        if (number < 1 || number >= AutomaticTries || now >= last)
        {
            return null;
        }

        var factor = Math.Clamp(jitter, MinJitter, MaxJitter);
        var next = now + TimeSpan.FromTicks((long)(Waits[number - 1].Ticks * factor));
        return next < last ? next : last;
    }
}

/// <summary>The jitter factor of the retry table, between <see cref="RetrySchedule.MinJitter"/> and <see cref="RetrySchedule.MaxJitter"/>; tests pin it.</summary>
internal interface IWebhookJitter
{
    /// <summary>The next factor.</summary>
    double Next();
}

/// <summary>A uniform factor in steps of one millionth.</summary>
internal sealed class WebhookJitter : IWebhookJitter
{
    private const int Steps = 1_000_000;

    public double Next() => RetrySchedule.MinJitter + (RandomNumberGenerator.GetInt32(0, Steps + 1) / (double)Steps * (RetrySchedule.MaxJitter - RetrySchedule.MinJitter));
}
