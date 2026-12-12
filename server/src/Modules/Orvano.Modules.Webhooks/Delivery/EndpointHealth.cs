namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// An endpoint's health (spec 0058, AC-13): only tries of messages that are not tests, started at or after
/// <c>health_reset_at</c>, and not refused for a missing secret count. A success clears <c>failing_since</c>; a failure
/// sets it when empty. A message that ends <c>failed</c> on an endpoint failing for <c>Webhooks:DisableAfter</c> turns it off.
/// </summary>
internal static class EndpointHealth
{
    /// <summary>The reason an endpoint turned itself off.</summary>
    public const string Failing = "failing";

    /// <summary>Whether a try counts for health.</summary>
    public static bool Counts(bool test, DateTimeOffset startedAt, DateTimeOffset? healthResetAt, DeliveryOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return !test && (healthResetAt is not { } reset || startedAt >= reset) && outcome.Error != DeliveryOutcome.SecretUnavailable;
    }

    /// <summary><c>failing_since</c> after a counted try.</summary>
    public static DateTimeOffset? After(DateTimeOffset? failingSince, DateTimeOffset startedAt, DeliveryOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.Status == DeliveryOutcome.Succeeded ? null : failingSince ?? startedAt;
    }

    /// <summary>Whether a message that just ended <c>failed</c> turns its enabled endpoint off.</summary>
    public static bool TurnsOff(bool enabled, DateTimeOffset? failingSince, DateTimeOffset now, TimeSpan disableAfter) =>
        enabled && failingSince is { } since && now - since >= disableAfter;
}
