using System.Text.Json;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

/// <summary>The payload of the <c>security_settings.updated</c> event (spec 0026). It never holds an email or a key.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Changed">The names of the settings whose effective value changed or whose override was removed: limit names, <c>sign_in_lock</c>, <c>password_min_length</c> or <c>breached_password_check</c>.</param>
/// <param name="Before">The effective value of each changed setting before the change, by name: a limit as <c>{max, window_seconds}</c>, the lock as <c>{max_failures, window_seconds}</c>, a password rule as its value.</param>
/// <param name="After">The effective value of each changed setting after the change, shaped like <paramref name="Before"/>.</param>
public sealed record SecuritySettingsUpdated(
    ProjectId ProjectId,
    IReadOnlyList<string> Changed,
    IReadOnlyDictionary<string, JsonElement> Before,
    IReadOnlyDictionary<string, JsonElement> After)
{
    /// <summary>The event type and audit action: <c>security_settings.updated</c>.</summary>
    public const string Type = "security_settings.updated";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<SecuritySettingsUpdated> Definition { get; } = new(
        Type,
        "A project's auth security settings changed",
        "Sent when a member changes the project's auth limits, failed sign in lock or password rules on the console's Auth Security page, including a reset to the instance default. Only the settings whose effective value changed or whose own value was reset are named, with their values before and after (equal when the value reset was the default's).",
        OrvanoJsonContext.Default.SecuritySettingsUpdated);
}
