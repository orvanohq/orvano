using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Modules.Auth.Passwords;

namespace Orvano.Modules.Auth.Security;

/// <summary>The names of the auth limits (spec 0026, "Limits and defaults"), as the API, metrics and logs spell them.</summary>
internal static class AuthLimitNames
{
    public const string SignInPerIp = "sign_in_per_ip";
    public const string SignUpPerIp = "sign_up_per_ip";
    public const string SignUpPerEmail = "sign_up_per_email";
    public const string EmailPerIp = "email_per_ip";
    public const string EmailPerEmail = "email_per_email";
    public const string PasscodePerEmail = "passcode_per_email";
    public const string OAuthStartPerIp = "oauth_start_per_ip";

    /// <summary>The console forgot password limits (spec 0026, AC-11): instance wide, no project.</summary>
    public const string AccountRecoveryPerIp = "account_recovery_per_ip";
    public const string AccountRecoveryPerEmail = "account_recovery_per_email";

    /// <summary>The seven project limits, in the order the API and the console list them.</summary>
    public static IReadOnlyList<string> Project { get; } =
        [SignInPerIp, SignUpPerIp, SignUpPerEmail, EmailPerIp, EmailPerEmail, PasscodePerEmail, OAuthStartPerIp];

    /// <summary>Whether a limit counts per email (else per address).</summary>
    public static bool IsPerEmail(string name) => name.EndsWith("_per_email", StringComparison.Ordinal);
}

/// <summary>The ranges every limit, lock and password rule must keep (spec 0026, AC-3).</summary>
internal static class SecurityRules
{
    public const int MinLimit = 1;
    public const int MaxLimit = 10_000;
    public const int MinLockFailures = 1;
    public const int MaxLockFailures = 100;
    public const int MinPasswordLength = PasswordRules.EndUserMinLength;
    public const int MaxPasswordLength = 64;

    /// <summary>The six windows a limit or the lock may use, in seconds.</summary>
    public static IReadOnlyList<int> WindowSeconds { get; } = [60, 300, 900, 3_600, 21_600, 86_400];

    public static bool IsWindow(TimeSpan window) =>
        window.Ticks % TimeSpan.TicksPerSecond == 0 && window.TotalSeconds <= int.MaxValue && IsWindowSeconds((int)window.TotalSeconds);

    public static bool IsWindowSeconds(int seconds) => WindowSeconds.Contains(seconds);
}

/// <summary>One limit as a project sees it: the effective values and whether they are the instance default.</summary>
internal sealed record LimitValue(int Max, int WindowSeconds, bool IsDefault)
{
    public TimeSpan Window => TimeSpan.FromSeconds(WindowSeconds);
}

/// <summary>A stored limit or lock override: a count and a window in seconds.</summary>
internal readonly record struct CountWindow(int Count, int WindowSeconds);

/// <summary>
/// What a project overrode (spec 0026, "Data model"): only the settings it set, in <c>auth.security_settings.overrides</c>.
/// Absent means the instance default applies.
/// </summary>
internal sealed record SecurityOverrides(
    IReadOnlyDictionary<string, CountWindow> Limits,
    CountWindow? SignInLock,
    int? PasswordMinLength,
    bool? BreachedPasswordCheck)
{
    public static SecurityOverrides None { get; } = new(new Dictionary<string, CountWindow>(StringComparer.Ordinal), null, null, null);

    public bool IsEmpty => Limits.Count == 0 && SignInLock is null && PasswordMinLength is null && BreachedPasswordCheck is null;

    /// <summary>The stored JSON document: <c>{"limits": {...}, "sign_in_lock": {...}, "password_min_length": n, "breached_password_check": b}</c>, only what is set.</summary>
    public string ToJson()
    {
        var root = new JsonObject();
        if (Limits.Count > 0)
        {
            var limits = new JsonObject();
            foreach (var name in AuthLimitNames.Project)
            {
                if (Limits.TryGetValue(name, out var limit))
                {
                    limits[name] = new JsonObject { ["max"] = limit.Count, ["window_seconds"] = limit.WindowSeconds };
                }
            }

            root["limits"] = limits;
        }

        if (SignInLock is { } signInLock)
        {
            root["sign_in_lock"] = new JsonObject { ["max_failures"] = signInLock.Count, ["window_seconds"] = signInLock.WindowSeconds };
        }

        if (PasswordMinLength is { } minLength)
        {
            root["password_min_length"] = minLength;
        }

        if (BreachedPasswordCheck is { } breach)
        {
            root["breached_password_check"] = breach;
        }

        return root.ToJsonString();
    }

    /// <summary>
    /// Reads a stored document field by field. A field that no longer validates (a hand edit, an older rule) is left out,
    /// so its default applies, and named in <paramref name="dropped"/> for a warning.
    /// </summary>
    public static SecurityOverrides Parse(string json, List<string> dropped)
    {
        ArgumentNullException.ThrowIfNull(dropped);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            dropped.Add("overrides");
            return None;
        }

        if (root is not JsonObject document)
        {
            dropped.Add("overrides");
            return None;
        }

        var limits = new Dictionary<string, CountWindow>(StringComparer.Ordinal);
        if (document["limits"] is JsonObject storedLimits)
        {
            foreach (var (name, node) in storedLimits)
            {
                if (AuthLimitNames.Project.Contains(name) && ReadPair(node, "max", out var max, out var window)
                    && max is >= SecurityRules.MinLimit and <= SecurityRules.MaxLimit && SecurityRules.IsWindowSeconds(window))
                {
                    limits[name] = new CountWindow(max, window);
                }
                else
                {
                    dropped.Add($"limits.{name}");
                }
            }
        }

        CountWindow? signInLock = null;
        if (document["sign_in_lock"] is { } lockNode)
        {
            if (ReadPair(lockNode, "max_failures", out var failures, out var window)
                && failures is >= SecurityRules.MinLockFailures and <= SecurityRules.MaxLockFailures && SecurityRules.IsWindowSeconds(window))
            {
                signInLock = new CountWindow(failures, window);
            }
            else
            {
                dropped.Add("sign_in_lock");
            }
        }

        int? minLength = null;
        if (document["password_min_length"] is { } lengthNode)
        {
            if (lengthNode is JsonValue lengthValue && lengthValue.TryGetValue<int>(out var length)
                && length is >= SecurityRules.MinPasswordLength and <= SecurityRules.MaxPasswordLength)
            {
                minLength = length;
            }
            else
            {
                dropped.Add("password_min_length");
            }
        }

        bool? breach = null;
        if (document["breached_password_check"] is { } breachNode)
        {
            if (breachNode is JsonValue breachValue && breachValue.TryGetValue<bool>(out var on))
            {
                breach = on;
            }
            else
            {
                dropped.Add("breached_password_check");
            }
        }

        return new SecurityOverrides(limits, signInLock, minLength, breach);
    }

    private static bool ReadPair(JsonNode? node, string countName, out int count, out int window)
    {
        count = 0;
        window = 0;
        return node is JsonObject pair
            && pair[countName] is JsonValue countValue && countValue.TryGetValue(out count)
            && pair["window_seconds"] is JsonValue windowValue && windowValue.TryGetValue(out window);
    }
}

/// <summary>
/// A project's effective security settings (spec 0026, AC-1): each override, else the instance default. What every limit
/// check, password rule and failure lock of an end user reads.
/// </summary>
internal sealed record SecuritySettings(
    IReadOnlyDictionary<string, LimitValue> Limits,
    LimitValue SignInLock,
    int PasswordMinLength,
    bool PasswordMinLengthIsDefault,
    bool BreachedPasswordCheck,
    bool BreachedPasswordCheckIsDefault,
    bool BreachedPasswordCheckAvailable,
    DateTimeOffset? UpdatedAt)
{
    /// <summary>Whether a new password of this project is sent to the breached password check.</summary>
    public bool ChecksBreaches => BreachedPasswordCheck && BreachedPasswordCheckAvailable;

    /// <summary>The settings from a project's overrides and the instance's options.</summary>
    public static SecuritySettings Resolve(SecurityOverrides overrides, AuthOptions options, DateTimeOffset? updatedAt)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(options);
        var limits = new Dictionary<string, LimitValue>(StringComparer.Ordinal);
        foreach (var (name, _, setting) in options.Limits.Defaults.Named())
        {
            limits[name] = overrides.Limits.TryGetValue(name, out var set)
                ? new LimitValue(set.Count, set.WindowSeconds, false)
                : new LimitValue(setting.Max, Seconds(setting.Window), true);
        }

        var signInLock = overrides.SignInLock is { } lockSet
            ? new LimitValue(lockSet.Count, lockSet.WindowSeconds, false)
            : new LimitValue(options.SignIn.MaxFailures, Seconds(options.SignIn.FailureWindow), true);
        var available = options.BreachedPasswords.Enabled;
        return new SecuritySettings(
            limits,
            signInLock,
            overrides.PasswordMinLength ?? PasswordRules.EndUserMinLength,
            overrides.PasswordMinLength is null,
            overrides.BreachedPasswordCheck ?? true,
            overrides.BreachedPasswordCheck is null,
            available,
            updatedAt);
    }

    /// <summary>
    /// The effective values for the audit diff and the event, keyed by setting name: a limit and the lock as
    /// <c>{max, window_seconds}</c> (the lock's count named <c>max_failures</c>), the two password rules as values.
    /// </summary>
    public IReadOnlyList<(string Name, object? Value)> AuditFields()
    {
        var fields = new List<(string Name, object? Value)>();
        foreach (var name in AuthLimitNames.Project)
        {
            var limit = Limits[name];
            fields.Add((name, new JsonObject { ["max"] = limit.Max, ["window_seconds"] = limit.WindowSeconds }));
        }

        fields.Add(("sign_in_lock", new JsonObject { ["max_failures"] = SignInLock.Max, ["window_seconds"] = SignInLock.WindowSeconds }));
        fields.Add(("password_min_length", PasswordMinLength));
        fields.Add(("breached_password_check", BreachedPasswordCheck));
        return fields;
    }

    /// <summary>
    /// The names of the settings whose effective value differs between two settings, or whose override went away: one that
    /// held the default's value changes nothing today, but from then on the project follows the default.
    /// </summary>
    public static IReadOnlyList<string> Changed(SecuritySettings before, SecuritySettings after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var old = before.AuditFields();
        var now = after.AuditFields();
        var changed = new List<string>();
        for (var i = 0; i < old.Count; i++)
        {
            if (!Same(old[i].Value, now[i].Value) || (!before.IsDefault(old[i].Name) && after.IsDefault(old[i].Name)))
            {
                changed.Add(old[i].Name);
            }
        }

        return changed;
    }

    private bool IsDefault(string name) => name switch
    {
        "sign_in_lock" => SignInLock.IsDefault,
        "password_min_length" => PasswordMinLengthIsDefault,
        "breached_password_check" => BreachedPasswordCheckIsDefault,
        _ => Limits[name].IsDefault,
    };

    private static bool Same(object? a, object? b) =>
        a is JsonNode left && b is JsonNode right ? JsonNode.DeepEquals(left, right) : Equals(a, b);

    private static int Seconds(TimeSpan window) => (int)Math.Min(int.MaxValue, Math.Round(window.TotalSeconds));

    /// <summary>Text for logs: a window in whole minutes or seconds.</summary>
    public static string Words(int seconds) =>
        seconds % 60 == 0 ? (seconds / 60).ToString(CultureInfo.InvariantCulture) + " minutes" : seconds.ToString(CultureInfo.InvariantCulture) + " seconds";
}
