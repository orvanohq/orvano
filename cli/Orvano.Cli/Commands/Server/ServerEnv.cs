using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Orvano.Cli.Commands.Dev;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// The server's <c>.env</c> (spec 0089, AC-10): the embedded <c>deploy/.env.example</c> with a header, the image tag
/// set, and the generated secrets and the domain set in place of their commented lines. Also reads one back (AC-16).
/// </summary>
internal static partial class ServerEnv
{
    public const string PostgresPassword = "POSTGRES_PASSWORD";
    public const string MasterKey = "ORVANO_MASTER_KEY";
    public const string ExecutorToken = "ORVANO_EXECUTOR_TOKEN";
    public const string SetupToken = "ORVANO_SETUP_TOKEN";
    public const string Domain = "ORVANO_DOMAIN";
    public const string Version = "ORVANO_VERSION";

    /// <summary>The console's own domain (spec 0105), empty for a console on <see cref="Domain"/>.</summary>
    public const string ConsoleDomain = "ORVANO_CONSOLE_DOMAIN";

    /// <summary>The console's own address, for a server behind another proxy (spec 0105); wins over <see cref="ConsoleDomain"/>.</summary>
    public const string ConsoleUrl = "ORVANO_CONSOLE_URL";

    /// <summary>The domain hosted sites live under; empty means <c>sites.</c> and <see cref="Domain"/>.</summary>
    public const string SitesDomain = "ORVANO_SITES_DOMAIN";

    /// <summary>The host folder of the local backup target (spec 0092, AC-23), set on a fresh install to <c>&lt;dir&gt;/backups</c>.</summary>
    public const string BackupPath = "ORVANO_BACKUP_PATH";

    /// <summary>IPv6 on the <c>client</c> network (spec 0101, AC-4), set to <c>false</c> only where Docker refuses it.</summary>
    public const string Ipv6 = "ORVANO_IPV6";

    /// <summary>The settings this command generates, in the order the plan lists them.</summary>
    public static readonly IReadOnlyList<string> Generated = [PostgresPassword, MasterKey, ExecutorToken, SetupToken];

    /// <summary>Every commented line the build may set: the generated ones, the domains, the backup folder and IPv6.</summary>
    public static readonly IReadOnlyList<string> Set = [.. Generated, Domain, ConsoleDomain, BackupPath, Ipv6];

    /// <summary>The console's own origin as Compose passes it to Orvano (spec 0105), or null when the console is on the main address.</summary>
    public static string? ConsoleOrigin(IReadOnlyDictionary<string, string> env) =>
        env.GetValueOrDefault(ConsoleUrl) is { Length: > 0 } url ? url.TrimEnd('/')
        : env.GetValueOrDefault(ConsoleDomain) is { Length: > 0 } domain ? $"https://{domain}"
        : null;

    [GeneratedRegex(@"^# (?<name>[A-Z][A-Z0-9_]*)=", RegexOptions.CultureInvariant)]
    private static partial Regex CommentedSetting();

    /// <summary>Fresh values from <see cref="RandomNumberGenerator"/>, in the formats of AC-10.</summary>
    public static Dictionary<string, string> NewSecrets() => new(StringComparer.Ordinal)
    {
        [PostgresPassword] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
        [MasterKey] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        [ExecutorToken] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
        [SetupToken] = DevStack.RandomText(DevStack.SetupTokenAlphabet, 32),
    };

    /// <summary>
    /// The file text: the header, then the template with <c>ORVANO_VERSION=</c> set and each name of
    /// <paramref name="values"/> set in place of its one <c># NAME=</c> line. A name with no such line, or more than
    /// one, is a build error of this CLI (<c>ServerAssetTests</c> keeps it from shipping).
    /// </summary>
    public static string Build(string template, IReadOnlyDictionary<string, string> values, string version, DateTimeOffset now)
    {
        var text = new StringBuilder()
            .Append("# Written by orvano server init on ").Append(now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(" (spec 0089).\n")
            .Append("# It holds this server's secrets: keep it private (mode 0600, root only) and never commit it.\n")
            .Append("# Back up ORVANO_MASTER_KEY apart from the database: without it the stored secrets cannot be read.\n")
            .Append("# Running orvano server init again never changes this file.\n\n");
        var done = new HashSet<string>(StringComparer.Ordinal);
        var versionSet = false;
        foreach (var raw in template.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw;
            if (line.StartsWith($"{Version}=", StringComparison.Ordinal))
            {
                if (versionSet)
                {
                    throw new InvalidOperationException($"The embedded .env.example sets {Version} more than once.");
                }

                line = $"{Version}={version}";
                versionSet = true;
            }
            else if (CommentedSetting().Match(line) is { Success: true } match && values.TryGetValue(match.Groups["name"].Value, out var value))
            {
                var name = match.Groups["name"].Value;
                if (!done.Add(name))
                {
                    throw new InvalidOperationException($"The embedded .env.example has more than one commented {name} line.");
                }

                line = $"{name}={value}";
            }

            text.Append(line).Append('\n');
        }

        var missing = values.Keys.Where(name => !done.Contains(name)).ToList();
        if (!versionSet || missing.Count > 0)
        {
            throw new InvalidOperationException($"The embedded .env.example has no line for {string.Join(", ", versionSet ? missing : [Version, .. missing])}.");
        }

        // The template ends with a newline, which the split turned into one empty last line.
        return text.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>
    /// <paramref name="value"/> as <c>.env</c> must hold it: in single quotes when Compose would read it otherwise (it expands
    /// a <c>$</c> and cuts at <c> #</c> in a value with no quotes).
    /// </summary>
    public static string Quote(string value) =>
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '.' or ':' or '@' or '%' or '+' or ',' or '=')
            ? value
            : $"'{value.Replace("'", "\\'", StringComparison.Ordinal)}'";

    /// <summary>How many <c># NAME=</c> lines the template holds for <paramref name="name"/> (for the asset tests).</summary>
    public static int CommentedLines(string template, string name) =>
        template.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Count(line => CommentedSetting().Match(line) is { Success: true } match && match.Groups["name"].Value == name);

    /// <summary>
    /// The settings of a <c>.env</c> (AC-16), each line read by <see cref="Setting"/>. The last line for a name wins, as in
    /// Compose.
    /// </summary>
    public static Dictionary<string, string> Read(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            if (Setting(raw) is { } setting)
            {
                values[setting.Name] = setting.Value;
            }
        }

        return values;
    }

    [GeneratedRegex(@"^\s*(?:export\s+)?(?<name>[A-Za-z_][A-Za-z0-9_.-]*)\s*[=:](?<value>.*)\z", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex SettingLine();

    /// <summary>
    /// One line of a <c>.env</c> as Compose reads it, or <see langword="null"/> for a blank line or a comment: <c>export</c>
    /// and spaces around the name do not count, a quoted value ends at its closing quote, and one with no quotes ends before
    /// a space and <c>#</c>. Variables in a value are not expanded.
    /// </summary>
    public static (string Name, string Value)? Setting(string line)
    {
        if (SettingLine().Match(line.TrimEnd('\r')) is not { Success: true } match)
        {
            return null;
        }

        var value = match.Groups["value"].Value.Trim();
        if (value.Length > 1 && value[0] is '"' or '\'')
        {
            return (match.Groups["name"].Value, Quoted(value));
        }

        var comment = value.IndexOf(" #", StringComparison.Ordinal);
        return (match.Groups["name"].Value, comment < 0 ? value : value[..comment].TrimEnd());
    }

    /// <summary>The text up to the closing quote, a quote after a backslash kept; the value as it is when nothing closes it.</summary>
    private static string Quoted(string value)
    {
        var text = new StringBuilder();
        for (var i = 1; i < value.Length; i++)
        {
            if (value[i] == value[0])
            {
                return text.ToString();
            }

            if (value[i] == '\\' && i + 1 < value.Length && (value[i + 1] == value[0] || (value[0] == '"' && value[i + 1] == '\\')))
            {
                i++;
            }

            text.Append(value[i]);
        }

        return value;
    }
}
