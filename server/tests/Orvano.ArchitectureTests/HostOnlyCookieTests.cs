using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// Every cookie Orvano sets is a <c>__Host-</c> cookie (spec 0076, AC-17): host only, <c>Secure</c>, <c>Path=/</c> and no
/// <c>Domain</c>, so a tenant page on <c>*.sites.&lt;domain&gt;</c> can neither read nor set or shadow it. The scan finds every
/// <c>Cookies.Append</c> and raw <c>Set-Cookie</c> write under <c>server/src</c>, resolves the cookie name to its string
/// constant and fails on a name without the prefix, or one it cannot resolve. Spec 0083 (AC-16) pins every read too
/// (<c>Request.Cookies[...]</c> and <c>Cookies.TryGetValue(...)</c>), so a page on a custom domain, even a parent of the
/// instance host, cannot plant a cookie Orvano trusts; and the console never reads <c>document.cookie</c>.
/// </summary>
public sealed partial class HostOnlyCookieTests
{
    private const string Prefix = "__Host-";

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Every_cookie_orvano_sets_is_a_host_cookie()
    {
        var root = RepoProjects.FindRepoRoot();
        var sources = Directory.EnumerateFiles(Path.Combine(root, "server", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).Replace('\\', '/').Split('/').Any(SkippedFolders.Contains))
            .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllText, StringComparer.Ordinal);

        var writes = sources.SelectMany(file => CookieNames(file.Value).Select(name => (File: file.Key, Name: name))).ToList();
        Assert.NotEmpty(writes);
        var offenders = writes
            .Select(w => (w.File, w.Name, Value: Resolve(w.Name, sources[w.File], sources.Values)))
            .Where(w => w.Value is null || !w.Value.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(w => $"{w.File}: {w.Name} = {w.Value ?? "(not resolved)"}")
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Every cookie must carry the {Prefix} prefix (spec 0076, AC-17). Found:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void Every_cookie_orvano_reads_is_a_host_cookie()
    {
        var root = RepoProjects.FindRepoRoot();
        var sources = Directory.EnumerateFiles(Path.Combine(root, "server", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).Replace('\\', '/').Split('/').Any(SkippedFolders.Contains))
            .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllText, StringComparer.Ordinal);

        var reads = sources.SelectMany(file => CookieReads(file.Value).Select(name => (File: file.Key, Name: name))).ToList();
        Assert.NotEmpty(reads);
        var offenders = reads
            .Select(r => (r.File, r.Name, Value: Resolve(r.Name, sources[r.File], sources.Values)))
            .Where(r => r.Value is null || !r.Value.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(r => $"{r.File}: {r.Name} = {r.Value ?? "(not resolved)"}")
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Every cookie Orvano reads must carry the {Prefix} prefix (spec 0083, AC-16). Found:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void The_console_never_reads_document_cookie()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "console", "src"), "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".ts", StringComparison.Ordinal) || path.EndsWith(".tsx", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains("document.cookie", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path))
            .ToList();
        Assert.True(offenders.Count == 0, $"The console must not read document.cookie (spec 0083, AC-16). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("var token = context.Request.Cookies[SessionTokens.Name];", "SessionTokens.Name")]
    [InlineData("if (request.Cookies.TryGetValue(\"tracker\", out var value))", "\"tracker\"")]
    public void The_scan_finds_a_planted_read(string source, string name) => Assert.Equal([name], CookieReads(source));

    [Theory]
    [InlineData("context.Response.Cookies.Append(ManifestFlow.CookieName, nonce, options);", "ManifestFlow.CookieName")]
    [InlineData("response.Cookies.Append(\"tracker\", id);", "\"tracker\"")]
    [InlineData("response.Headers.Append(\"Set-Cookie\", $\"{Name}={token}; Path=/\");", "Name")]
    [InlineData("response.Headers.Append(HeaderNames.SetCookie, $\"{CookieName}=x\");", "CookieName")]
    public void The_scan_finds_a_planted_write(string source, string name) => Assert.Equal([name], CookieNames(source));

    [Fact]
    public void A_name_resolves_in_its_own_file_then_through_the_type_it_names()
    {
        string[] all =
        [
            "public static class ApiHeaders { public const string SessionCookie = \"__Host-orvano_session\"; }",
            "class SessionTokens { public const string Name = ApiHeaders.SessionCookie; }",
            "class Other { private const string Name = \"postgres\"; }",
        ];
        Assert.Equal("__Host-orvano_session", Resolve("Name", all[1], all));
        Assert.Equal("postgres", Resolve("Name", all[2], all));
        Assert.Equal("tracker", Resolve("\"tracker\"", all[1], all));
        Assert.Null(Resolve("Unknown", all[1], all));
    }

    internal static List<string> CookieNames(string source) =>
        [.. AppendCall().Matches(source).Select(m => m.Groups["name"].Value.Trim()), .. RawHeader().Matches(source).Select(m => m.Groups["name"].Value.Trim())];

    internal static List<string> CookieReads(string source) =>
        [.. IndexRead().Matches(source).Select(m => m.Groups["name"].Value.Trim()), .. TryGetRead().Matches(source).Select(m => m.Groups["name"].Value.Trim())];

    // A literal answers itself; a bare name resolves in the file that uses it; Type.Member in the file that declares Type.
    private static string? Resolve(string expression, string file, IEnumerable<string> all, int depth = 0)
    {
        if (expression.Length >= 2 && expression[0] == '"' && expression[^1] == '"')
        {
            return expression[1..^1];
        }

        if (depth > 5)
        {
            return null;
        }

        var parts = expression.Split('.');
        var member = parts[^1];
        var home = parts.Length == 1
            ? file
            : all.FirstOrDefault(s => Regex.IsMatch(s, $@"\b(?:class|record|struct|interface)\s+{Regex.Escape(parts[^2])}\b"));
        if (home is null)
        {
            return null;
        }

        var declaration = ConstantDeclaration().Matches(home).FirstOrDefault(m => m.Groups["name"].Value == member);
        return declaration is null ? null : Resolve(declaration.Groups["value"].Value.Trim(), home, all, depth + 1);
    }

    [GeneratedRegex(@"\bCookies\[\s*(?<name>[^\]]+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex IndexRead();

    [GeneratedRegex(@"\bCookies\.TryGetValue\(\s*(?<name>[^,]+),", RegexOptions.CultureInvariant)]
    private static partial Regex TryGetRead();

    [GeneratedRegex(@"\bCookies\.Append\(\s*(?<name>[^,]+),", RegexOptions.CultureInvariant)]
    private static partial Regex AppendCall();

    [GeneratedRegex(@"(?:""Set-Cookie""|HeaderNames\.SetCookie)\s*,\s*\$""\{(?<name>[^}]+)\}=", RegexOptions.CultureInvariant)]
    private static partial Regex RawHeader();

    [GeneratedRegex(@"\b(?:const|static\s+readonly)\s+string\s+(?<name>\w+)\s*=\s*(?<value>""[^""]*""|[\w.]+)\s*;", RegexOptions.CultureInvariant)]
    private static partial Regex ConstantDeclaration();
}
