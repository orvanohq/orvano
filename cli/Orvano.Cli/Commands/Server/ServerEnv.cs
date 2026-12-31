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

    /// <summary>How many <c># NAME=</c> lines the template holds for <paramref name="name"/> (for the asset tests).</summary>
    public static int CommentedLines(string template, string name) =>
        template.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Count(line => CommentedSetting().Match(line) is { Success: true } match && match.Groups["name"].Value == name);

    /// <summary>
    /// The settings of a <c>.env</c> (AC-16): <c>KEY=value</c> lines, comments and blank lines skipped, one pair of
    /// surrounding quotes and a trailing <c>\r</c> removed. The last line for a name wins, as in Compose.
    /// </summary>
    public static Dictionary<string, string> Read(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line["export ".Length..].TrimStart();
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            var value = line[(equals + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
            {
                value = value[1..^1];
            }

            values[line[..equals].Trim()] = value;
        }

        return values;
    }
}
