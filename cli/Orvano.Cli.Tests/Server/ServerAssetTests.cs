using System.Text;
using Orvano.Cli.Commands.Server;

namespace Orvano.Cli.Tests.Server;

/// <summary>
/// The files <c>orvano server init</c> writes (spec 0089, AC-10): the embedded copies equal <c>deploy/</c>, and the
/// <c>.env</c> template holds exactly one line for each setting the command sets.
/// </summary>
public sealed class ServerAssetTests
{
    private static readonly string Repo = FindRepo();

    private static string FindRepo()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Orvano.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The tests run outside the repo.");
    }

    private static string Template => Encoding.UTF8.GetString(ServerAssets.EnvExample);

    [Fact]
    public void The_embedded_files_equal_the_repo_files()
    {
        Assert.Equal(File.ReadAllBytes(Path.Combine(Repo, "deploy", "compose.yaml")), ServerAssets.Compose);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Repo, "deploy", "Caddyfile")), ServerAssets.Caddyfile);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Repo, "deploy", ".env.example")), ServerAssets.EnvExample);
    }

    [Fact]
    public void Each_set_name_has_exactly_one_commented_line_and_the_version_one_set_line()
    {
        foreach (var name in ServerEnv.Set)
        {
            Assert.True(ServerEnv.CommentedLines(Template, name) == 1, $".env.example must hold exactly one '# {name}=' line.");
        }

        Assert.Single(Template.Split('\n'), line => line.StartsWith("ORVANO_VERSION=", StringComparison.Ordinal));
    }

    [Fact]
    public void The_built_env_sets_every_value_and_leaves_the_file_variant_commented()
    {
        var values = ServerEnv.NewSecrets();
        values[ServerEnv.Domain] = "orvano.example.com";

        var text = ServerEnv.Build(Template, values, "0.4.0", new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero));
        var read = ServerEnv.Read(text);

        Assert.StartsWith("# Written by orvano server init on 2026-12-14", text, StringComparison.Ordinal);
        Assert.Equal("0.4.0", read[ServerEnv.Version]);
        foreach (var (name, value) in values)
        {
            Assert.Equal(value, read[name]);
        }

        Assert.False(read.ContainsKey("ORVANO_MASTER_KEY_FILE"));
        Assert.Contains("# ORVANO_MASTER_KEY_FILE=", text, StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{64}$", read[ServerEnv.PostgresPassword]);
        Assert.Matches("^[0-9a-f]{64}$", read[ServerEnv.ExecutorToken]);
        Assert.Equal(32, Convert.FromBase64String(read[ServerEnv.MasterKey]).Length);
        Assert.Matches("^[0-9ABCDEFGHJKMNPQRSTVWXYZ]{32}$", read[ServerEnv.SetupToken]);
    }

    [Fact]
    public void Two_runs_never_share_a_secret()
    {
        var first = ServerEnv.NewSecrets();
        var second = ServerEnv.NewSecrets();

        foreach (var name in ServerEnv.Generated)
        {
            Assert.NotEqual(first[name], second[name]);
        }
    }

    [Fact]
    public void The_reader_takes_quotes_export_crlf_and_the_last_line()
    {
        var read = ServerEnv.Read("# a comment\r\nexport ORVANO_DOMAIN=\"a.example.com\"\r\n\r\nPOSTGRES_PASSWORD='x y'\r\nORVANO_DOMAIN=b.example.com\r\nnot a setting\r\n");

        Assert.Equal("b.example.com", read["ORVANO_DOMAIN"]);
        Assert.Equal("x y", read["POSTGRES_PASSWORD"]);
        Assert.Equal(2, read.Count);
    }

    [Theory]
    [InlineData("localhost", "localhost")]
    [InlineData(" Orvano.Example.COM ", "orvano.example.com")]
    [InlineData("xn--bcher-kva.example", "xn--bcher-kva.example")]
    [InlineData("a-b.c-d.io", "a-b.c-d.io")]
    [InlineData("example", null)]
    [InlineData("example.com.", null)]
    [InlineData("-a.example.com", null)]
    [InlineData("a-.example.com", null)]
    [InlineData("a_b.example.com", null)]
    [InlineData("bücher.example", null)]
    [InlineData("203.0.113.7", null)]
    [InlineData("[2001:db8::1]", null)]
    [InlineData("a..example.com", null)]
    [InlineData("https://example.com", null)]
    public void The_domain_rule(string text, string? expected) => Assert.Equal(expected, ServerAnswers.NormalizeDomain(text));

    [Fact]
    public void The_domain_rule_caps_labels_and_length()
    {
        Assert.NotNull(ServerAnswers.NormalizeDomain($"{new string('a', 63)}.example.com"));
        Assert.Null(ServerAnswers.NormalizeDomain($"{new string('a', 64)}.example.com"));
        Assert.Null(ServerAnswers.NormalizeDomain(string.Join('.', Enumerable.Repeat(new string('a', 60), 5)) + ".com"));
    }

    [Theory]
    [InlineData("10.213.0.1", true)]
    [InlineData("10.213.255.254", true)]
    [InlineData("10.212.0.1", false)]
    [InlineData("192.168.1.2", false)]
    [InlineData("::1", false)]
    public void The_sandbox_pool_overlap(string address, bool overlaps) =>
        Assert.Equal(overlaps, ServerProbe.InSandboxPool(System.Net.IPAddress.Parse(address)));

    [Fact]
    public void The_redactor_hides_every_secret_in_lines_and_errors()
    {
        var redactor = new Redactor();
        redactor.Add("abcdef123456");
        redactor.Add("abcdef123456789");
        redactor.Add("short");
        using var inner = new StringWriter();
        using (var writer = redactor.Wrap(inner))
        {
            writer.Write("one abcdef123456789 two");
            writer.WriteLine(" abcdef123456 short");
            writer.Write("tail abcdef123456");
        }

        Assert.Equal("one [redacted] two [redacted] short\ntail [redacted]", inner.ToString());
        var cleaned = redactor.Clean(new Core.CliException("cli.x", "detail abcdef123456", "hint abcdef123456", 1));
        Assert.Equal("detail [redacted]", cleaned.Detail);
        Assert.Equal("hint [redacted]", cleaned.Hint);
    }

    [Fact]
    public void The_redactor_hides_the_json_escaped_and_url_encoded_forms_too()
    {
        var redactor = new Redactor();
        redactor.Add("pa\"ss wörd!");

        Assert.Equal("{\"password\":\"[redacted]\"}", redactor.Clean("{\"password\":\"pa\\\"ss wörd!\"}"));
        Assert.Equal("{\"password\":\"[redacted]\"}", redactor.Clean("{\"password\":\"pa\\u0022ss w\\u00F6rd!\"}"));
        Assert.Equal("smtp://u:[redacted]@host", redactor.Clean("smtp://u:pa%22ss%20w%C3%B6rd%21@host"));
        Assert.Equal("[redacted]", redactor.Clean("pa\"ss wörd!"));
    }
}
