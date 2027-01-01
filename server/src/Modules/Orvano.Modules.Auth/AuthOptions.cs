using Microsoft.Extensions.Options;
using Orvano.Modules.Auth.Setup;

namespace Orvano.Modules.Auth;

/// <summary>The <c>Auth</c> settings (spec 0010, "Configuration required"). Checked at startup; every error names its setting.</summary>
internal sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>
    /// A setup token chosen ahead (Compose <c>ORVANO_SETUP_TOKEN</c>): 24 to 128 Crockford base32 characters after
    /// removing spaces and <c>-</c>. Empty or spaces mean unset. Ignored once the instance is claimed.
    /// </summary>
    public string? SetupToken { get; set; }

    public SessionSettings Sessions { get; set; } = new();

    public SignInSettings SignIn { get; set; } = new();

    public PasswordSettings Password { get; set; } = new();

    public InvitationSettings Invitations { get; set; } = new();

    /// <summary>End user sessions and their tokens (spec 0016): <c>Auth:UserSessions:</c>.</summary>
    public UserSessionSettings UserSessions { get; set; } = new();

    /// <summary>The breached password check (spec 0018): <c>Auth:BreachedPasswords:</c>.</summary>
    public BreachedPasswordSettings BreachedPasswords { get; set; } = new();

    /// <summary>The verification and password reset links (spec 0018): <c>Auth:UserEmails:</c>.</summary>
    public UserEmailSettings UserEmails { get; set; } = new();

    /// <summary>Magic links and passcodes (spec 0021): <c>Auth:Passwordless:</c>.</summary>
    public PasswordlessSettings Passwordless { get; set; } = new();

    /// <summary>The console account emails (spec 0024): <c>Auth:AccountEmails:</c>.</summary>
    public AccountEmailSettings AccountEmails { get; set; } = new();

    /// <summary>Google and Apple sign in (spec 0022): <c>Auth:OAuth:</c>.</summary>
    public OAuthSettings OAuth { get; set; } = new();

    /// <summary>The auth limits (spec 0026): <c>Auth:Limits:</c>.</summary>
    public LimitSettings Limits { get; set; } = new();

    /// <summary>CLI logins, the sessions the <c>orvano</c> CLI holds (spec 0031): <c>Auth:CliSessions:</c>.</summary>
    public CliSessionSettings CliSessions { get; set; } = new();

    /// <summary>The CLI's device code sign in requests (spec 0031): <c>Auth:CliLogins:</c>.</summary>
    public CliLoginSettings CliLogins { get; set; } = new();

    /// <summary>Extra origins the CSRF check accepts, each an absolute <c>http</c> or <c>https</c> origin. For the AppHost's console dev server only.</summary>
    public IList<string> AllowedOrigins { get; } = [];

    /// <summary>The pinned token, normalized, or <see langword="null"/> when unset.</summary>
    public string? PinnedSetupToken => string.IsNullOrWhiteSpace(SetupToken) ? null : SetupTokenFormat.Normalize(SetupToken);

    internal sealed class SessionSettings
    {
        public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromDays(7);

        public TimeSpan Lifetime { get; set; } = TimeSpan.FromDays(30);

        public int MaxPerAccount { get; set; } = 50;
    }

    internal sealed class CliSessionSettings
    {
        /// <summary>A CLI login not used for this long ends: 1 to 90 days, 30 days by default.</summary>
        public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromDays(30);

        /// <summary>A CLI login ends this long after it began: at least the idle timeout, at most 365 days, 90 days by default.</summary>
        public TimeSpan Lifetime { get; set; } = TimeSpan.FromDays(90);

        /// <summary>CLI logins one account may hold; the least recently used ends past it. 1 to 100.</summary>
        public int MaxPerAccount { get; set; } = 20;
    }

    internal sealed class CliLoginSettings
    {
        /// <summary>How long a sign in request waits for its approval: 2 to 30 minutes, 10 by default.</summary>
        public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>The polling interval the CLI starts with: 1 to 30 seconds, 5 by default.</summary>
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);
    }

    internal sealed class UserSessionSettings
    {
        /// <summary>How long an access token works: 1 minute to 1 hour, 15 minutes by default.</summary>
        public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);

        /// <summary>A session not refreshed for this long ends: 1 hour to 365 days, 30 days by default.</summary>
        public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromDays(30);

        /// <summary>A session ends this long after it began, however often it refreshes: at least the idle timeout, at most 400 days.</summary>
        public TimeSpan Lifetime { get; set; } = TimeSpan.FromDays(365);

        /// <summary>Sessions one user may hold in one project; the oldest is evicted past it. 1 to 1000.</summary>
        public int MaxPerUser { get; set; } = 50;

        /// <summary>How long the previous refresh token still gets the same new token back: 0 to 60 seconds, 0 meaning no grace.</summary>
        public TimeSpan RefreshReuseGrace { get; set; } = TimeSpan.FromSeconds(10);
    }

    internal sealed class SignInSettings
    {
        public int MaxFailures { get; set; } = 5;

        /// <summary>Failed console passwords from one address, whatever the email, before it waits out the window (spec 0101, AC-8).</summary>
        public int MaxFailuresPerAddress { get; set; } = 50;

        public TimeSpan FailureWindow { get; set; } = TimeSpan.FromMinutes(15);
    }

    internal sealed class InvitationSettings
    {
        /// <summary>How long an invite link works (spec 0011): 1 hour to 30 days.</summary>
        public TimeSpan Lifetime { get; set; } = TimeSpan.FromDays(7);
    }

    internal sealed class BreachedPasswordSettings
    {
        /// <summary>Whether new passwords are checked against Pwned Passwords. Compose: <c>ORVANO_BREACHED_PASSWORD_CHECK</c>.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>The range API, or a mirror of it: an absolute http or https URL ending in <c>/</c>. Compose: <c>ORVANO_BREACHED_PASSWORD_RANGE_URL</c>.</summary>
        public string RangeUrl { get; set; } = "https://api.pwnedpasswords.com/range/";

        /// <summary>How long one range request may take before the password is accepted unchecked: 500 milliseconds to 10 seconds.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(2);
    }

    internal sealed class UserEmailSettings
    {
        /// <summary>How long a verification link works: 1 hour to 6 days (spec 0017 refuses an email that expires 7 days out).</summary>
        public TimeSpan VerificationLifetime { get; set; } = TimeSpan.FromDays(1);

        /// <summary>How long a password reset link works: 5 minutes to 24 hours.</summary>
        public TimeSpan PasswordResetLifetime { get; set; } = TimeSpan.FromHours(1);
    }

    internal sealed class PasswordlessSettings
    {
        /// <summary>How long a magic link works: 5 minutes to 1 hour.</summary>
        public TimeSpan MagicLinkLifetime { get; set; } = TimeSpan.FromMinutes(15);

        /// <summary>How long a passcode works: 5 minutes to 1 hour.</summary>
        public TimeSpan PasscodeLifetime { get; set; } = TimeSpan.FromMinutes(10);
    }

    internal sealed class AccountEmailSettings
    {
        /// <summary>How long a console password reset link works: 5 minutes to 24 hours.</summary>
        public TimeSpan PasswordResetLifetime { get; set; } = TimeSpan.FromHours(1);
    }

    internal sealed class OAuthSettings
    {
        /// <summary>How long a started sign in may take to come back from the provider: 2 to 30 minutes.</summary>
        public TimeSpan FlowLifetime { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>How long the one time code the app's page receives works: 1 to 10 minutes.</summary>
        public TimeSpan CodeLifetime { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>How long one discovery, key or token request to a provider may take: 1 to 60 seconds.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The origin the callback URL is built on, such as <c>https://orvano.example.com</c>; empty uses the request's
        /// own scheme and host. Compose: <c>ORVANO_OAUTH_CALLBACK_BASE_URL</c>.
        /// </summary>
        public string? CallbackBaseUrl { get; set; }

        public ProviderSettings Google { get; set; } = new() { DiscoveryUrl = "https://accounts.google.com/.well-known/openid-configuration" };

        public ProviderSettings Apple { get; set; } = new() { DiscoveryUrl = "https://appleid.apple.com/.well-known/openid-configuration" };

        /// <summary>The settings of one provider.</summary>
        public ProviderSettings For(string provider) => provider == Orvano.Modules.Auth.OAuth.OAuthProviderNames.Apple ? Apple : Google;

        /// <summary>The callback base with no trailing slash, or <see langword="null"/> when unset.</summary>
        public string? CallbackBase => string.IsNullOrWhiteSpace(CallbackBaseUrl) ? null : OriginRules.Normalize(CallbackBaseUrl);
    }

    internal sealed class ProviderSettings
    {
        /// <summary>The provider's OpenID Connect discovery document: an absolute https URL, or http on a loopback host (a stub).</summary>
        public string DiscoveryUrl { get; set; } = "";
    }

    internal sealed class LimitSettings
    {
        /// <summary>Whether the auth limits count and refuse at all. Compose: <c>ORVANO_AUTH_LIMITS_ENABLED</c>. Off for load tests only.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>The keys one limit tracks at most: 1,000 to 10,000,000. Past it, ended windows are swept and then the earliest ending key is evicted.</summary>
        public int MaxTrackedKeys { get; set; } = 100_000;

        /// <summary>The instance defaults of the seven project limits, which a project may override.</summary>
        public LimitDefaults Defaults { get; set; } = new();

        /// <summary>The console forgot password limit per address (instance wide).</summary>
        public LimitSetting AccountRecoveryPerIp { get; set; } = new() { Max = 10, Window = TimeSpan.FromHours(1) };

        /// <summary>The console forgot password limit per email (instance wide).</summary>
        public LimitSetting AccountRecoveryPerEmail { get; set; } = new() { Max = 5, Window = TimeSpan.FromHours(1) };
    }

    internal sealed class LimitDefaults
    {
        public LimitSetting SignInPerIp { get; set; } = new() { Max = 30, Window = TimeSpan.FromMinutes(5) };

        public LimitSetting SignUpPerIp { get; set; } = new() { Max = 20, Window = TimeSpan.FromHours(1) };

        public LimitSetting SignUpPerEmail { get; set; } = new() { Max = 5, Window = TimeSpan.FromHours(1) };

        public LimitSetting EmailPerIp { get; set; } = new() { Max = 20, Window = TimeSpan.FromHours(1) };

        public LimitSetting EmailPerEmail { get; set; } = new() { Max = 5, Window = TimeSpan.FromHours(1) };

        public LimitSetting PasscodePerEmail { get; set; } = new() { Max = 10, Window = TimeSpan.FromMinutes(15) };

        public LimitSetting OAuthStartPerIp { get; set; } = new() { Max = 30, Window = TimeSpan.FromMinutes(5) };

        /// <summary>The setting of a limit by its name in the API (<see cref="Security.AuthLimitNames"/>), with the name of its configuration key.</summary>
        public IEnumerable<(string Name, string Key, LimitSetting Setting)> Named() =>
        [
            (Security.AuthLimitNames.SignInPerIp, nameof(SignInPerIp), SignInPerIp),
            (Security.AuthLimitNames.SignUpPerIp, nameof(SignUpPerIp), SignUpPerIp),
            (Security.AuthLimitNames.SignUpPerEmail, nameof(SignUpPerEmail), SignUpPerEmail),
            (Security.AuthLimitNames.EmailPerIp, nameof(EmailPerIp), EmailPerIp),
            (Security.AuthLimitNames.EmailPerEmail, nameof(EmailPerEmail), EmailPerEmail),
            (Security.AuthLimitNames.PasscodePerEmail, nameof(PasscodePerEmail), PasscodePerEmail),
            (Security.AuthLimitNames.OAuthStartPerIp, nameof(OAuthStartPerIp), OAuthStartPerIp),
        ];
    }

    /// <summary>One limit: at most <see cref="Max"/> requests per <see cref="Window"/>.</summary>
    internal sealed class LimitSetting
    {
        /// <summary>1 to 10,000.</summary>
        public int Max { get; set; }

        /// <summary>One of 1 minute, 5 minutes, 15 minutes, 1 hour, 6 hours or 1 day.</summary>
        public TimeSpan Window { get; set; }
    }

    internal sealed class PasswordSettings
    {
        /// <summary>The most hashes a server may run at once, whatever its size.</summary>
        public const int MaxHashes = 64;

        /// <summary>Password hashes running at once: 1 to 64, by default one a processor within 2 to 64.</summary>
        public int MaxConcurrentHashes { get; set; } = DefaultHashes(Environment.ProcessorCount);

        /// <summary>The default hash limit of a machine with this many processors.</summary>
        public static int DefaultHashes(int processors) => Math.Clamp(processors, 2, MaxHashes);
    }
}

/// <summary>Checks <see cref="AuthOptions"/>. A bad setup token is named, never shown.</summary>
internal sealed class AuthOptionsValidator : IValidateOptions<AuthOptions>
{
    public ValidateOptionsResult Validate(string? name, AuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();

        if (options.PinnedSetupToken is { } pinned && !SetupTokenFormat.IsValidPinned(pinned))
        {
            errors.Add($"The setting Auth:SetupToken must be {SetupTokenFormat.MinPinnedLength} to {SetupTokenFormat.MaxPinnedLength} Crockford base32 characters (0-9 and A-Z without I, L, O and U) after removing spaces and dashes. Leave it empty to get a new token in the logs at each start.");
        }

        var sessions = options.Sessions;
        if (sessions.IdleTimeout < TimeSpan.FromMinutes(5) || sessions.IdleTimeout > TimeSpan.FromDays(30))
        {
            errors.Add("The setting Auth:Sessions:IdleTimeout must be between 00:05:00 and 30.00:00:00.");
        }

        if (sessions.Lifetime < sessions.IdleTimeout || sessions.Lifetime > TimeSpan.FromDays(90))
        {
            errors.Add("The setting Auth:Sessions:Lifetime must be at least Auth:Sessions:IdleTimeout and at most 90.00:00:00.");
        }

        if (sessions.MaxPerAccount is < 1 or > 1_000)
        {
            errors.Add("The setting Auth:Sessions:MaxPerAccount must be between 1 and 1000.");
        }

        var cli = options.CliSessions;
        if (cli.IdleTimeout < TimeSpan.FromDays(1) || cli.IdleTimeout > TimeSpan.FromDays(90))
        {
            errors.Add("The setting Auth:CliSessions:IdleTimeout must be between 1.00:00:00 and 90.00:00:00.");
        }

        if (cli.Lifetime < cli.IdleTimeout || cli.Lifetime < TimeSpan.FromDays(1) || cli.Lifetime > TimeSpan.FromDays(365))
        {
            errors.Add("The setting Auth:CliSessions:Lifetime must be at least Auth:CliSessions:IdleTimeout and between 1.00:00:00 and 365.00:00:00.");
        }

        if (cli.MaxPerAccount is < 1 or > 100)
        {
            errors.Add("The setting Auth:CliSessions:MaxPerAccount must be between 1 and 100.");
        }

        var cliLogins = options.CliLogins;
        if (cliLogins.Lifetime < TimeSpan.FromMinutes(2) || cliLogins.Lifetime > TimeSpan.FromMinutes(30))
        {
            errors.Add("The setting Auth:CliLogins:Lifetime must be between 00:02:00 and 00:30:00.");
        }

        if (cliLogins.PollInterval < TimeSpan.FromSeconds(1) || cliLogins.PollInterval > TimeSpan.FromSeconds(30) || cliLogins.PollInterval.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            errors.Add("The setting Auth:CliLogins:PollInterval must be a whole number of seconds between 00:00:01 and 00:00:30.");
        }

        var users = options.UserSessions;
        if (users.AccessTokenLifetime < TimeSpan.FromMinutes(1) || users.AccessTokenLifetime > TimeSpan.FromHours(1))
        {
            errors.Add("The setting Auth:UserSessions:AccessTokenLifetime must be between 00:01:00 and 01:00:00.");
        }

        if (users.IdleTimeout < TimeSpan.FromHours(1) || users.IdleTimeout > TimeSpan.FromDays(365))
        {
            errors.Add("The setting Auth:UserSessions:IdleTimeout must be between 01:00:00 and 365.00:00:00.");
        }

        if (users.Lifetime < users.IdleTimeout || users.Lifetime > TimeSpan.FromDays(400))
        {
            errors.Add("The setting Auth:UserSessions:Lifetime must be at least Auth:UserSessions:IdleTimeout and at most 400.00:00:00.");
        }

        if (users.MaxPerUser is < 1 or > 1_000)
        {
            errors.Add("The setting Auth:UserSessions:MaxPerUser must be between 1 and 1000.");
        }

        if (users.RefreshReuseGrace < TimeSpan.Zero || users.RefreshReuseGrace > TimeSpan.FromSeconds(60))
        {
            errors.Add("The setting Auth:UserSessions:RefreshReuseGrace must be between 00:00:00 and 00:01:00.");
        }

        if (options.Invitations.Lifetime < TimeSpan.FromHours(1) || options.Invitations.Lifetime > TimeSpan.FromDays(30))
        {
            errors.Add("The setting Auth:Invitations:Lifetime must be between 01:00:00 and 30.00:00:00.");
        }

        if (options.SignIn.MaxFailures is < 1 or > 100)
        {
            errors.Add("The setting Auth:SignIn:MaxFailures must be between 1 and 100.");
        }

        if (options.SignIn.MaxFailuresPerAddress is < 1 or > 100_000)
        {
            errors.Add("The setting Auth:SignIn:MaxFailuresPerAddress must be between 1 and 100000.");
        }

        if (options.SignIn.FailureWindow < TimeSpan.FromMinutes(1) || options.SignIn.FailureWindow > TimeSpan.FromDays(1))
        {
            errors.Add("The setting Auth:SignIn:FailureWindow must be between 00:01:00 and 1.00:00:00.");
        }

        if (options.Password.MaxConcurrentHashes is < 1 or > AuthOptions.PasswordSettings.MaxHashes)
        {
            errors.Add($"The setting Auth:Password:MaxConcurrentHashes must be between 1 and {AuthOptions.PasswordSettings.MaxHashes}.");
        }

        var breached = options.BreachedPasswords;
        if (!Uri.TryCreate(breached.RangeUrl, UriKind.Absolute, out var rangeUrl) || (rangeUrl.Scheme != Uri.UriSchemeHttp && rangeUrl.Scheme != Uri.UriSchemeHttps)
            || !breached.RangeUrl.EndsWith('/') || !string.IsNullOrEmpty(rangeUrl.Query) || !string.IsNullOrEmpty(rangeUrl.Fragment) || !string.IsNullOrEmpty(rangeUrl.UserInfo))
        {
            errors.Add("The setting Auth:BreachedPasswords:RangeUrl must be an absolute http or https URL ending in /, with no query, such as https://api.pwnedpasswords.com/range/.");
        }

        if (breached.Timeout < TimeSpan.FromMilliseconds(500) || breached.Timeout > TimeSpan.FromSeconds(10))
        {
            errors.Add("The setting Auth:BreachedPasswords:Timeout must be between 00:00:00.5 and 00:00:10.");
        }

        var emails = options.UserEmails;
        if (emails.VerificationLifetime < TimeSpan.FromHours(1) || emails.VerificationLifetime > TimeSpan.FromDays(6))
        {
            errors.Add("The setting Auth:UserEmails:VerificationLifetime must be between 01:00:00 and 6.00:00:00.");
        }

        if (emails.PasswordResetLifetime < TimeSpan.FromMinutes(5) || emails.PasswordResetLifetime > TimeSpan.FromHours(24))
        {
            errors.Add("The setting Auth:UserEmails:PasswordResetLifetime must be between 00:05:00 and 1.00:00:00.");
        }

        var passwordless = options.Passwordless;
        if (passwordless.MagicLinkLifetime < TimeSpan.FromMinutes(5) || passwordless.MagicLinkLifetime > TimeSpan.FromHours(1))
        {
            errors.Add("The setting Auth:Passwordless:MagicLinkLifetime must be between 00:05:00 and 01:00:00.");
        }

        if (passwordless.PasscodeLifetime < TimeSpan.FromMinutes(5) || passwordless.PasscodeLifetime > TimeSpan.FromHours(1))
        {
            errors.Add("The setting Auth:Passwordless:PasscodeLifetime must be between 00:05:00 and 01:00:00.");
        }

        var accountEmails = options.AccountEmails;
        if (accountEmails.PasswordResetLifetime < TimeSpan.FromMinutes(5) || accountEmails.PasswordResetLifetime > TimeSpan.FromHours(24))
        {
            errors.Add("The setting Auth:AccountEmails:PasswordResetLifetime must be between 00:05:00 and 1.00:00:00.");
        }

        var oauth = options.OAuth;
        if (oauth.FlowLifetime < TimeSpan.FromMinutes(2) || oauth.FlowLifetime > TimeSpan.FromMinutes(30))
        {
            errors.Add("The setting Auth:OAuth:FlowLifetime must be between 00:02:00 and 00:30:00.");
        }

        if (oauth.CodeLifetime < TimeSpan.FromMinutes(1) || oauth.CodeLifetime > TimeSpan.FromMinutes(10))
        {
            errors.Add("The setting Auth:OAuth:CodeLifetime must be between 00:01:00 and 00:10:00.");
        }

        if (oauth.Timeout < TimeSpan.FromSeconds(1) || oauth.Timeout > TimeSpan.FromSeconds(60))
        {
            errors.Add("The setting Auth:OAuth:Timeout must be between 00:00:01 and 00:01:00.");
        }

        if (!string.IsNullOrWhiteSpace(oauth.CallbackBaseUrl) && oauth.CallbackBase is null)
        {
            errors.Add("The setting Auth:OAuth:CallbackBaseUrl must be empty or an absolute http or https URL with no path, query or user name, such as https://orvano.example.com.");
        }

        foreach (var (providerName, settings) in new[] { ("Google", oauth.Google), ("Apple", oauth.Apple) })
        {
            if (!Orvano.Modules.Auth.OAuth.DiscoveryRules.IsAllowedUrl(settings.DiscoveryUrl))
            {
                errors.Add($"The setting Auth:OAuth:{providerName}:DiscoveryUrl must be an absolute https URL, or http on a loopback host such as http://127.0.0.1:5005/.well-known/openid-configuration.");
            }
        }

        var limits = options.Limits;
        if (limits.MaxTrackedKeys is < 1_000 or > 10_000_000)
        {
            errors.Add("The setting Auth:Limits:MaxTrackedKeys must be between 1000 and 10000000.");
        }

        foreach (var (_, key, setting) in limits.Defaults.Named())
        {
            CheckLimit(errors, $"Auth:Limits:Defaults:{key}", setting);
        }

        CheckLimit(errors, "Auth:Limits:AccountRecoveryPerIp", limits.AccountRecoveryPerIp);
        CheckLimit(errors, "Auth:Limits:AccountRecoveryPerEmail", limits.AccountRecoveryPerEmail);

        for (var i = 0; i < options.AllowedOrigins.Count; i++)
        {
            if (OriginRules.Normalize(options.AllowedOrigins[i]) is null)
            {
                errors.Add($"The setting Auth:AllowedOrigins:{i} must be an absolute http or https origin with no path, such as http://localhost:3000.");
            }
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void CheckLimit(List<string> errors, string name, AuthOptions.LimitSetting setting)
    {
        if (setting.Max is < Security.SecurityRules.MinLimit or > Security.SecurityRules.MaxLimit)
        {
            errors.Add($"The setting {name}:Max must be between {Security.SecurityRules.MinLimit} and {Security.SecurityRules.MaxLimit}.");
        }

        if (!Security.SecurityRules.IsWindow(setting.Window))
        {
            errors.Add($"The setting {name}:Window must be one of 00:01:00, 00:05:00, 00:15:00, 01:00:00, 06:00:00 or 1.00:00:00.");
        }
    }
}

/// <summary>Origins as the CSRF check compares them: scheme and host lowercased, a default port removed.</summary>
internal static class OriginRules
{
    /// <summary>The normalized origin, or <see langword="null"/> when the text is not an absolute http or https origin with no path.</summary>
    public static string? Normalize(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin) || !Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.AbsolutePath is not ("/" or "") || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return Format(uri.Scheme, uri.IdnHost, uri.IsDefaultPort ? null : uri.Port);
    }

    /// <summary>The origin of a request: its scheme and host after the forwarded headers stage.</summary>
    public static string Of(string scheme, string host)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        ArgumentNullException.ThrowIfNull(host);
        return Normalize($"{scheme}://{host}") ?? $"{scheme}://{host}".ToLowerInvariant();
    }

    private static string Format(string scheme, string host, int? port)
    {
        var lowered = host.ToLowerInvariant();
        if (lowered.Contains(':', StringComparison.Ordinal) && !lowered.StartsWith('['))
        {
            lowered = $"[{lowered}]";
        }

        return port is { } p ? $"{scheme.ToLowerInvariant()}://{lowered}:{p}" : $"{scheme.ToLowerInvariant()}://{lowered}";
    }
}
