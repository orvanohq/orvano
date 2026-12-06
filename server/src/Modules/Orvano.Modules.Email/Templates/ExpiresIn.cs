namespace Orvano.Modules.Email.Templates;

/// <summary>
/// The <c>{{expires_in}}</c> words (spec 0017, "Templates and rendering"): rounded down, so the email never promises
/// more time than the link has. Up to 90 minutes in minutes, below 48 hours in hours, else in days. The console's
/// <c>render.ts</c> keeps the same rule.
/// </summary>
internal static class ExpiresIn
{
    public static string Words(int minutes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minutes, 1);
        if (minutes <= 90)
        {
            return Plural(minutes, "minute");
        }

        return minutes < 48 * 60 ? Plural(minutes / 60, "hour") : Plural(minutes / (24 * 60), "day");
    }

    /// <summary>The whole minutes from <paramref name="requestedAt"/> to <paramref name="expiresAt"/>, rounded up, at least 1.</summary>
    public static int Minutes(DateTimeOffset requestedAt, DateTimeOffset expiresAt) =>
        Math.Max(1, (int)Math.Ceiling((expiresAt - requestedAt).TotalMinutes));

    private static string Plural(int count, string unit) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{count} {unit}{(count == 1 ? "" : "s")}");
}
