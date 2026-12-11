namespace Orvano.Modules.Storage.References;

/// <summary>
/// The expiry of a row's signed file link (spec 0051, AC-6): <c>ceil((now + lifetime) / step) × step</c> in whole Unix
/// seconds, so every read within one step gets the same link (an image stays cached) and a link lives at least
/// <c>lifetime</c> and at most <c>lifetime + step</c>.
/// </summary>
internal static class RowLinkExpiry
{
    public static long Of(DateTimeOffset now, TimeSpan lifetime, TimeSpan step)
    {
        var stepSeconds = (long)step.TotalSeconds;
        if (stepSeconds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(step), "The step is at least one second.");
        }

        // Any fraction of a second counts as a whole one, so the link never lives less than the lifetime.
        var earliest = (long)Math.Ceiling((now + lifetime).ToUnixTimeMilliseconds() / 1000d);
        return (earliest + stepSeconds - 1) / stepSeconds * stepSeconds;
    }
}
