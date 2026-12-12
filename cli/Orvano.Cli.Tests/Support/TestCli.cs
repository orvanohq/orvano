using System.Text.Json.Nodes;
using Orvano.Cli.Core;

namespace Orvano.Cli.Tests.Support;

/// <summary>A clock the test moves by hand; the CLI's waits move it too.</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>
/// Runs the CLI in process against a <see cref="FakeApi"/>, in a temp working folder with its own config folder,
/// environment, stdin and clock. Nothing touches the real home folder or network.
/// </summary>
internal sealed class TestCli : IDisposable
{
    public const string Url = "https://orvano.example.com";
    public const string Token = "orl_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";
    public const string OtherToken = "orl_zyxwvtsrqpnmkjhgfedcba9876543210zyxwvtsrqpnmkjhg";
    public const string ProjectId = "prj_01jf0000000000000000000000";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-cli-tests", Guid.NewGuid().ToString("N"));
    private int _keys;

    public TestCli()
    {
        Directory.CreateDirectory(Work);
        Directory.CreateDirectory(Home);
        Env["ORVANO_CONFIG_DIR"] = ConfigFolder;
    }

    public FakeApi Api { get; } = new();

    /// <summary>The <c>docker</c> the dev commands run (spec 0059).</summary>
    public FakeDocker Docker { get; } = new();

    /// <summary>Ports something else listens on, as <see cref="CliHost.IsPortFree"/> answers.</summary>
    public HashSet<int> BusyPorts { get; } = [];

    public Dictionary<string, string> Env { get; } = new(StringComparer.Ordinal);

    public string Work => Path.Combine(_root, "work");

    public string Home => Path.Combine(_root, "home");

    public string ConfigFolder => Path.Combine(_root, "config");

    public string CredentialsPath => Path.Combine(ConfigFolder, "credentials.json");

    public string MigrationsFolder => Path.Combine(Work, "orvano", "migrations");

    public string Input { get; set; } = "";

    public bool Terminal { get; set; }

    public ManualTime Time { get; } = new(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));

    public List<string> Opened { get; } = [];

    public List<TimeSpan> Waits { get; } = [];

    public bool BrowserOpens { get; set; } = true;

    public string Out { get; private set; } = "";

    public string Error { get; private set; } = "";

    public JsonNode OutJson => JsonNode.Parse(Out)!;

    public JsonNode ErrorJson => JsonNode.Parse(Error.Trim().Split('\n')[^1])!;

    public CliHost Host(TextWriter output, TextWriter error) => new()
    {
        Out = output,
        Error = error,
        In = new StringReader(Input),
        InputIsTerminal = Terminal,
        GetEnvironment = name => Env.TryGetValue(name, out var value) ? value : null,
        WorkingDirectory = Work,
        HomeDirectory = Home,
        MachineName = "test-box",
        Time = Time,
        Delay = (wait, _) =>
        {
            Waits.Add(wait);
            Time.Advance(wait);
            return Task.CompletedTask;
        },
        Handler = Api,
        OpenBrowser = url =>
        {
            Opened.Add(url);
            return BrowserOpens;
        },
        Jitter = () => TimeSpan.Zero,
        NewIdempotencyKey = () => $"key-{++_keys}",
        Version = "1.2.3",
        RunProcess = Docker.RunAsync,
        IsPortFree = port => !BusyPorts.Contains(port),
    };

    public async Task<int> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await Cli.RunAsync(args, Host(output, error), TestContext.Current.CancellationToken, handleCtrlC: false);
        Out = output.ToString();
        Error = error.ToString();
        return code;
    }

    /// <summary>Saves a credential for <see cref="Url"/> (and makes it the default), as a login would.</summary>
    public void SignIn(string url = Url, string token = Token, DateTimeOffset? expiresAt = null)
    {
        Directory.CreateDirectory(ConfigFolder);
        var file = File.Exists(CredentialsPath) ? JsonNode.Parse(File.ReadAllText(CredentialsPath))!.AsObject() : new JsonObject { ["version"] = 1, ["instances"] = new JsonObject() };
        file["default_url"] = url;
        file["instances"]![url] = new JsonObject
        {
            ["token"] = token,
            ["session_id"] = "ses_01jf0000000000000000000000",
            ["account_email"] = "ada@example.com",
            ["expires_at"] = (expiresAt ?? Time.Now.AddDays(90)).ToString("O"),
            ["saved_at"] = Time.Now.ToString("O"),
        };
        File.WriteAllText(CredentialsPath, file.ToJsonString());
    }

    public JsonObject? Credentials => File.Exists(CredentialsPath) ? JsonNode.Parse(File.ReadAllText(CredentialsPath))!.AsObject() : null;

    /// <summary>Writes <c>.orvano/link.json</c> in the working folder.</summary>
    public void Link(string url = Url, string projectId = ProjectId, string name = "blog")
    {
        Directory.CreateDirectory(Path.Combine(Work, ".orvano"));
        File.WriteAllText(Path.Combine(Work, ".orvano", "link.json"),
            new JsonObject { ["version"] = 1, ["url"] = url, ["project_id"] = projectId, ["project_name"] = name }.ToJsonString());
    }

    public string WriteMigration(string file, string json)
    {
        Directory.CreateDirectory(MigrationsFolder);
        var path = Path.Combine(MigrationsFolder, file);
        File.WriteAllText(path, json);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        Api.Dispose();
    }
}

/// <summary>The API's answers the tests share.</summary>
internal static class Answers
{
    public const string Session = """
        {"session":{"id":"ses_01jf0000000000000000000000","kind":"cli","created_at":"2026-12-08T12:00:00Z","last_seen_at":"2026-12-08T12:00:00Z","idle_expires_at":"2027-01-07T12:00:00Z","expires_at":"2027-03-08T12:00:00Z"},
         "account":{"id":"acc_01jf0000000000000000000000","email":"ada@example.com","name":"Ada"},
         "organization":{"id":"org_01jf0000000000000000000000","name":"Acme","slug":"acme"},"role":"developer","access":"granted"}
        """;

    public const string Claimed = """{"claimed":true}""";

    public static string Projects(params (string Id, string Name)[] projects) =>
        new JsonObject
        {
            ["data"] = new JsonArray([.. projects.Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["name"] = p.Name, ["created_at"] = "2026-12-01T00:00:00Z" })]),
            ["next_cursor"] = null,
        }.ToJsonString();

    public static string Migration(string id, string status, string? description, long? version = null, string confirm = "[]", string warnings = "[]", string sql = "[\"CREATE TABLE posts ()\"]", string appliedAt = "2026-12-08T10:00:00Z") =>
        $$"""
        {"id":"{{id}}","status":"{{status}}","description":{{(description is null ? "null" : $"\"{description}\"")}},"operations":[],"sql":{{sql}},"warnings":{{warnings}},"confirm":{{confirm}},
         "version":{{(version is null ? "null" : version.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))}},"created_at":"2026-12-08T09:00:00Z","applied_at":{{(status == "applied" ? $"\"{appliedAt}\"" : "null")}}}
        """;

    public static string Page(params string[] migrations) => $$"""{"data":[{{string.Join(",", migrations)}}],"next_cursor":null}""";

    public static string DryRun(string result, int status = 201) => $$"""{"dry_run":true,"status":{{status}},"result":{{result}},"effects":[]}""";
}
