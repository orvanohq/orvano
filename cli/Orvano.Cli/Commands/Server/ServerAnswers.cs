using System.Globalization;
using System.Net;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>The admin of the claim (AC-8).</summary>
internal sealed record ServerAdmin(string Email, string Name, string Organization, string Password);

/// <summary>The SMTP settings to save (AC-8, AC-13).</summary>
internal sealed record ServerSmtp(string Host, int Port, string Security, string? Username, string? Password, string FromAddress, string? FromName);

/// <summary>What the flags of <c>orvano server init</c> carry, before any prompt (AC-9).</summary>
internal sealed record ServerFlags
{
    public string? Domain { get; init; }

    /// <summary>The console's own domain (spec 0105), or null for a console on <see cref="Domain"/>.</summary>
    public string? ConsoleDomain { get; init; }

    public string? AdminEmail { get; init; }

    public string? AdminName { get; init; }

    public string? Organization { get; init; }

    public string? AdminPasswordFile { get; init; }

    public bool NoSmtp { get; init; }

    public string? SmtpHost { get; init; }

    public int? SmtpPort { get; init; }

    public string? SmtpSecurity { get; init; }

    public string? SmtpUsername { get; init; }

    public string? SmtpPasswordFile { get; init; }

    public string? SmtpFrom { get; init; }

    public string? SmtpFromName { get; init; }

    /// <summary>Whether any SMTP flag is set.</summary>
    public bool AnySmtp => SmtpHost is not null || SmtpPort is not null || SmtpSecurity is not null || SmtpUsername is not null
        || SmtpPasswordFile is not null || SmtpFrom is not null || SmtpFromName is not null;
}

/// <summary>
/// The answers of <c>orvano server init</c> (spec 0089, AC-8, AC-9): each from its flag, else from a prompt in a
/// terminal, else <c>cli.input_required</c>; each checked by the rules the server applies (spec 0010), so a bad value
/// stops here instead of after a five minute start. Every password read is added to the run's <see cref="Redactor"/>.
/// </summary>
internal sealed class ServerAnswers(CliContext context, ServerFlags flags, Redactor redactor)
{
    public const string DefaultAdminName = "Admin";
    public const string DefaultOrganization = "Orvano";
    public const int MinPasswordLength = 12;
    public const int MaxPrompts = 5;

    public const string PasswordRule = "12 characters or more. Known breached passwords are refused while the server can reach the internet.";

    public static readonly IReadOnlyList<string> Securities = ["starttls", "tls", "none"];

    private CliHost Host => context.Host;

    private bool _stdinTaken;

    // ---- The checks of flags, before anything runs (AC-9) ------------------------------------------------------

    /// <summary>The flag combinations refused outright, whatever the instance holds.</summary>
    public void CheckFlags()
    {
        if (flags.NoSmtp && flags.AnySmtp)
        {
            throw CliErrors.Usage("--no-smtp cannot be passed with the other --smtp flags.", "Pass --no-smtp alone, or the SMTP flags without it.");
        }

        if ((flags.SmtpUsername is null) != (flags.SmtpPasswordFile is null))
        {
            throw CliErrors.Usage("--smtp-username and --smtp-password-file come together.", "Pass both, or neither for a mail server that takes no sign in.");
        }

        if (flags.AdminPasswordFile == "-" && flags.SmtpPasswordFile == "-")
        {
            throw CliErrors.Usage("Only one password file can be standard input (-).", "Pass a file path for one of --admin-password-file and --smtp-password-file.");
        }

        if (flags.Domain is { } domain && NormalizeDomain(domain) is null)
        {
            throw CliErrors.InputInvalid($"--domain {domain} is not a domain this server can serve.", DomainHint);
        }

        if (flags.ConsoleDomain is { } console && NormalizeDomain(console) is null)
        {
            throw CliErrors.Usage($"--console-domain {console} is not a domain this server can serve.", "Pass a DNS name such as console.example.com, or leave --console-domain out to keep the console on --domain.");
        }
    }

    // ---- Domain ------------------------------------------------------------------------------------------------

    public const string DomainHint = "Pass localhost, or a DNS name such as orvano.example.com: letters, digits and dashes, in ASCII (punycode for international names), not an IP address.";

    /// <summary>
    /// The checks of a console domain against the server's own names (spec 0105, AC-16), the ones Orvano also makes when it
    /// starts: another name than <paramref name="domain"/>, and not the sites domain or under it.
    /// </summary>
    public static void CheckConsoleDomain(string console, string domain, string sites)
    {
        const string Hint = "Use another name for the console, such as console.example.com, or leave it out to keep the console on the main domain.";
        if (string.Equals(console, domain, StringComparison.OrdinalIgnoreCase))
        {
            throw CliErrors.Usage($"The console domain {console} is the main domain too.", Hint);
        }

        if (string.Equals(console, sites, StringComparison.OrdinalIgnoreCase) || console.EndsWith("." + sites, StringComparison.OrdinalIgnoreCase))
        {
            throw CliErrors.Usage($"The console domain {console} is inside the sites domain {sites}, where hosted sites live.", Hint);
        }
    }

    public string Domain()
    {
        if (flags.Domain is { } flag)
        {
            return NormalizeDomain(flag) ?? throw CliErrors.InputInvalid($"--domain {flag} is not a domain this server can serve.", DomainHint);
        }

        RequireTerminal("The domain is missing.", "--domain <name>");
        return AskValid("Domain (such as orvano.example.com, or localhost): ", null, NormalizeDomain, DomainHint);
    }

    /// <summary>
    /// <c>localhost</c>, or a DNS name of two or more labels, at most 253 characters, each label 1 to 63 of
    /// <c>a-z</c>, <c>0-9</c> and <c>-</c> with no <c>-</c> at either end (AC-8); trimmed and lower cased. An IP
    /// address, a trailing dot or a character outside ASCII is <see langword="null"/>.
    /// </summary>
    public static string? NormalizeDomain(string text)
    {
        var domain = text.Trim().ToLowerInvariant();
        if (domain == "localhost")
        {
            return domain;
        }

        if (domain.Length is 0 or > 253 || IPAddress.TryParse(domain.Trim('[', ']'), out _))
        {
            return null;
        }

        var labels = domain.Split('.');
        if (labels.Length < 2)
        {
            return null;
        }

        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' || !label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            {
                return null;
            }
        }

        // A name of digits only in its last label reads as an address to many tools, and no public suffix is one.
        return labels[^1].All(char.IsAsciiDigit) ? null : domain;
    }

    // ---- Admin (AC-8, AC-9) ------------------------------------------------------------------------------------

    public ServerAdmin Admin()
    {
        var email = flags.AdminEmail is { } emailFlag
            ? Email(emailFlag) ?? throw CliErrors.InputInvalid($"--admin-email {emailFlag} is not an email address.", EmailHint)
            : Ask("The admin email is missing.", "--admin-email <address>", "Admin email: ", null, Email, EmailHint);
        var name = flags.AdminName is { } nameFlag
            ? Name(nameFlag) ?? throw CliErrors.InputInvalid($"--admin-name {nameFlag} is not a name.", NameHint)
            : context.Interactive ? AskValid($"Admin name [{DefaultAdminName}]: ", DefaultAdminName, Name, NameHint) : DefaultAdminName;
        var organization = flags.Organization is { } organizationFlag
            ? OrganizationName(organizationFlag) ?? throw CliErrors.InputInvalid($"--organization {organizationFlag} is not an organization name.", OrganizationHint)
            : context.Interactive ? AskValid($"Organization [{DefaultOrganization}]: ", DefaultOrganization, OrganizationName, OrganizationHint) : DefaultOrganization;
        return new ServerAdmin(email, name, organization, AdminPassword());
    }

    /// <summary>The admin password from <c>--admin-password-file</c>, or asked twice with no echo.</summary>
    public string AdminPassword()
    {
        if (flags.AdminPasswordFile is { } file)
        {
            var password = ReadPasswordFile(file, "--admin-password-file");
            return password.Length >= MinPasswordLength ? password
                : throw CliErrors.InputInvalid($"The password in --admin-password-file is shorter than {MinPasswordLength} characters.", $"Use a password of {PasswordRule}");
        }

        RequireTerminal("The admin password is missing.", "--admin-password-file <path>");
        return AskNewPassword();
    }

    /// <summary>Whether a refused password can be asked again (AC-12): only from a prompt.</summary>
    public bool CanAskPasswordAgain => flags.AdminPasswordFile is null && context.Interactive;

    /// <summary>Asks the admin password again after the server refused one, with its reason (AC-12).</summary>
    public string AskPasswordAgain(string reason)
    {
        Host.Error.WriteLine($"The server refused that password: {reason}");
        return AskNewPassword();
    }

    private string AskNewPassword()
    {
        Host.Error.WriteLine(PasswordRule);
        for (var tries = 0; ; tries++)
        {
            var first = Secret("Admin password: ");
            if (first.Length < MinPasswordLength)
            {
                Retry(tries, $"The password is shorter than {MinPasswordLength} characters.");
                continue;
            }

            var second = Secret("Admin password again: ");
            if (first != second)
            {
                Retry(tries, "The two passwords differ.");
                continue;
            }

            return first;
        }
    }

    // ---- SMTP (AC-8, AC-9) -------------------------------------------------------------------------------------

    /// <summary>The SMTP settings to save, or <see langword="null"/> to skip SMTP.</summary>
    public ServerSmtp? Smtp(string domain)
    {
        if (flags.NoSmtp)
        {
            return null;
        }

        if (!flags.AnySmtp)
        {
            if (!context.Interactive)
            {
                throw CliErrors.InputRequired("The SMTP settings are missing.", "--smtp-host <host> with --smtp-from <address>, or --no-smtp");
            }

            var yes = (context.Ask("Set up SMTP now? [Y/n] ") ?? "n").Trim().ToLowerInvariant();
            if (yes is not ("" or "y" or "yes"))
            {
                return null;
            }
        }

        var ask = context.Interactive;
        var host = flags.SmtpHost is { } hostFlag
            ? SmtpHost(hostFlag) ?? throw CliErrors.InputInvalid($"--smtp-host {hostFlag} is not a host name.", SmtpHostHint)
            : Ask("The SMTP host is missing.", "--smtp-host <host>", "SMTP host: ", null, SmtpHost, SmtpHostHint);
        var security = flags.SmtpSecurity is { } securityFlag
            ? Security(securityFlag) ?? throw CliErrors.InputInvalid($"--smtp-security {securityFlag} is not one of starttls, tls and none.", SecurityHint)
            : ask ? AskValid("SMTP security (starttls, tls or none) [starttls]: ", "starttls", Security, SecurityHint) : "starttls";
        var defaultPort = DefaultPort(security).ToString(CultureInfo.InvariantCulture);
        var port = flags.SmtpPort is { } portFlag
            ? portFlag is >= 1 and <= 65535 ? portFlag : throw CliErrors.InputInvalid($"--smtp-port {portFlag} is not a port.", "Pass a port from 1 to 65535, such as 587.")
            : int.Parse(ask ? AskValid($"SMTP port [{defaultPort}]: ", defaultPort, Port, "Type a port from 1 to 65535.") : defaultPort, CultureInfo.InvariantCulture);

        string? username = null;
        string? password = null;
        if (flags.SmtpUsername is { } usernameFlag)
        {
            username = usernameFlag.Trim().Length > 0 && !usernameFlag.Any(char.IsControl) ? usernameFlag.Trim()
                : throw CliErrors.InputInvalid("--smtp-username is empty.", "Pass the mail server's sign in name, or leave out both --smtp-username and --smtp-password-file.");
            password = ReadPasswordFile(flags.SmtpPasswordFile!, "--smtp-password-file");
            if (password.Length == 0)
            {
                throw CliErrors.InputInvalid("The file in --smtp-password-file is empty.", "Put the mail server's password in it.");
            }
        }
        else if (ask)
        {
            username = Optional(context.Ask("SMTP username (leave empty for none): "));
            password = username is null ? null : AskSmtpPassword();
        }

        var defaultFrom = $"no-reply@{domain}";
        var from = flags.SmtpFrom is { } fromFlag
            ? Email(fromFlag) ?? throw CliErrors.InputInvalid($"--smtp-from {fromFlag} is not an email address.", EmailHint)
            : Ask("The SMTP from address is missing.", "--smtp-from <address>", $"From address [{defaultFrom}]: ", defaultFrom, Email, EmailHint);
        var fromName = flags.SmtpFromName is { } fromNameFlag
            ? FromName(fromNameFlag) ?? throw CliErrors.InputInvalid($"--smtp-from-name {fromNameFlag} is not a name.", FromNameHint)
            : ask ? Optional(AskValid("From name (optional): ", "", FromName, FromNameHint)) : null;
        return new ServerSmtp(host, port, security, username, password, from, fromName);
    }

    private string AskSmtpPassword()
    {
        for (var tries = 0; ; tries++)
        {
            var password = Secret("SMTP password: ");
            if (password.Length > 0)
            {
                return password;
            }

            Retry(tries, "A username needs its password.");
        }
    }

    public static int DefaultPort(string security) => security switch
    {
        "tls" => 465,
        "none" => 25,
        _ => 587,
    };

    // ---- The rules -------------------------------------------------------------------------------------------

    public const string EmailHint = "Use an address such as you@example.com.";
    public const string NameHint = "Use 1 to 100 characters with no control characters.";
    public const string FromNameHint = "Use up to 100 characters with no control characters.";
    public const string OrganizationHint = "Use 1 to 63 characters with no control characters.";
    public const string SmtpHostHint = "Use the mail server's name, such as smtp.example.com, with no spaces.";
    public const string SecurityHint = "Use starttls, tls or none.";

    /// <summary>Spec 0010's account email rule: 3 to 254 characters, exactly one <c>@</c> with text on both sides, no spaces.</summary>
    public static string? Email(string text)
    {
        var email = text.Trim();
        var at = email.IndexOf('@', StringComparison.Ordinal);
        return email.Length is >= 3 and <= 254 && at > 0 && at == email.LastIndexOf('@') && at < email.Length - 1
            && !email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? email : null;
    }

    /// <summary>Spec 0010's name rule: 1 to 100 characters once trimmed, no control characters.</summary>
    public static string? Name(string text) => Bounded(text, 100);

    public static string? OrganizationName(string text) => Bounded(text, 63);

    private static string? FromName(string text) => Bounded(text, 100);

    private static string? Bounded(string text, int max)
    {
        var trimmed = text.Trim();
        return trimmed.EnumerateRunes().Count() is var length && length >= 1 && length <= max && !trimmed.Any(char.IsControl) ? trimmed : null;
    }

    public static string? SmtpHost(string text)
    {
        var host = text.Trim();
        return host.Length is >= 1 and <= 253 && !host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '@') ? host : null;
    }

    public static string? Security(string text) => text.Trim().ToLowerInvariant() is var value && Securities.Contains(value) ? value : null;

    private static string? Port(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535 ? port.ToString(CultureInfo.InvariantCulture) : null;

    private static string? Optional(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // ---- Prompts and files ---------------------------------------------------------------------------------------

    private void RequireTerminal(string detail, string flag)
    {
        if (!context.Interactive)
        {
            throw CliErrors.InputRequired(detail, flag);
        }
    }

    private string Ask(string missing, string flag, string prompt, string? fallback, Func<string, string?> rule, string hint)
    {
        RequireTerminal(missing, flag);
        return AskValid(prompt, fallback, rule, hint);
    }

    /// <summary>Asks until the rule takes the answer; an empty answer takes <paramref name="fallback"/> when there is one.</summary>
    private string AskValid(string prompt, string? fallback, Func<string, string?> rule, string hint)
    {
        for (var tries = 0; ; tries++)
        {
            var answer = context.Ask(prompt) ?? throw CliErrors.InputRequired("The input ended before every answer was given.", "the flags of orvano server init");
            if (answer.Trim().Length == 0 && fallback is not null)
            {
                return fallback;
            }

            if (rule(answer) is { } valid)
            {
                return valid;
            }

            Retry(tries, hint);
        }
    }

    private string Secret(string prompt)
    {
        context.Output.Prompt(prompt);
        var secret = Host.ReadSecret() ?? throw CliErrors.InputRequired("The input ended before the password was given.", "--admin-password-file <path>");
        redactor.Add(secret);
        return secret;
    }

    private void Retry(int tries, string why)
    {
        if (tries + 1 >= MaxPrompts)
        {
            throw CliErrors.InputInvalid($"No valid answer after {MaxPrompts} tries: {why}", "Run the command again, or pass the answers as flags.");
        }

        Host.Error.WriteLine(why);
    }

    /// <summary>A password file (AC-9): a path, or <c>-</c> for standard input; read once, one trailing newline removed.</summary>
    private string ReadPasswordFile(string file, string flag)
    {
        string text;
        if (file == "-")
        {
            if (_stdinTaken)
            {
                throw CliErrors.Usage("Standard input was already read.", $"Pass a file path to {flag}.");
            }

            _stdinTaken = true;
            text = Host.In.ReadToEnd();
        }
        else
        {
            var path = Path.GetFullPath(file, Host.WorkingDirectory);
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw CliErrors.InputInvalid($"{flag} {file} cannot be read.", "Pass a file you can read that holds the password.");
            }
        }

        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            text = text[..^2];
        }
        else if (text.EndsWith('\n'))
        {
            text = text[..^1];
        }

        redactor.Add(text);
        return text;
    }
}
