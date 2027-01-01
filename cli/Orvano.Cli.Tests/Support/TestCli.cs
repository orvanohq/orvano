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

    /// <summary>An agent token (spec 0033) and what <c>agent_token.get_current</c> answers for it.</summary>
    public const string AgentToken = "ora_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";

    public const string AgentCurrent = $$"""
        {"id":"agt_01jf0000000000000000000000","project":{"id":"{{ProjectId}}","name":"blog"},"name":"Claude Code","scopes":["functions.write","storage.write"],
         "dry_run_only":false,"secret_hint":"cdef","status":"live","issued_by":{"id":"acc_01jf0000000000000000000000","name":"Ada"},
         "expires_at":"2026-12-08T20:00:00Z","revoked_at":null,"revoked_reason":null,"last_used_at":null,"created_at":"2026-12-08T12:00:00Z","updated_at":"2026-12-08T12:00:00Z"}
        """;

    /// <summary>Signs in with the agent token and scripts <c>agent_token.get_current</c>.</summary>
    public void SignInAgent()
    {
        SignIn(token: AgentToken);
        Api.On(HttpMethod.Get, "/v1/agent_token", 200, AgentCurrent);
    }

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

    /// <summary>Whether standard output is a terminal.</summary>
    public bool OutputTerminal { get; set; }

    public ManualTime Time { get; } = new(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));

    public List<string> Opened { get; } = [];

    public List<TimeSpan> Waits { get; } = [];

    public bool BrowserOpens { get; set; } = true;

    public string Out { get; private set; } = "";

    public string Error { get; private set; } = "";

    public JsonNode OutJson => JsonNode.Parse(Out)!;

    public JsonNode ErrorJson => JsonNode.Parse(Error.Trim().Split('\n')[^1])!;

    // ---- Spec 0089: the machine orvano server init reads ----------------------------------------------------------

    public string Os { get; set; } = "linux";

    public string CliVersion { get; set; } = "1.2.3";

    public int Cpus { get; set; } = 4;

    public long? Memory { get; set; } = 8L * 1024 * 1024 * 1024;

    public long? Free { get; set; } = 100L * 1024 * 1024 * 1024;

    public List<System.Net.IPAddress> Interfaces { get; } = [System.Net.IPAddress.Parse("192.0.2.10")];

    /// <summary>Ports that cannot be bound, as (port, udp).</summary>
    public HashSet<(int Port, bool Udp)> BusyBinds { get; } = [];

    public List<System.Net.IPAddress> Dns { get; } = [];

    /// <summary>Whether the HTTPS check through Caddy passes.</summary>
    public bool TlsOk { get; set; }

    /// <summary>A host whose certificate is not there yet, whatever <see cref="TlsOk"/> says of the others.</summary>
    public string? TlsPending { get; set; }

    public CliHost Host(TextWriter output, TextWriter error)
    {
        var input = new StringReader(Input);
        return HostOver(output, error, input);
    }

    private CliHost HostOver(TextWriter output, TextWriter error, StringReader input) => new()
    {
        Out = output,
        Error = error,
        In = input,
        ReadSecret = input.ReadLine,
        Os = Os,
        ProcessorCount = Cpus,
        MemoryBytes = () => Memory,
        FreeBytes = _ => Free,
        InterfaceAddresses = () => Interfaces,
        CanBind = (port, udp) => !BusyBinds.Contains((port, udp)),
        ResolveHost = (_, _) => Task.FromResult<IReadOnlyList<System.Net.IPAddress>>([.. Dns]),
        CheckTls = (_, name, _) => Task.FromResult(TlsOk && name != TlsPending ? null : "tlsv1 alert internal error"),
        InputIsTerminal = Terminal,
        OutputIsTerminal = OutputTerminal,
        GetEnvironment = name => Env.TryGetValue(name, out var value) ? value : null,
        WorkingDirectory = Work,
        HomeDirectory = Home,
        MachineName = "test-box",
        Time = Time,
        Delay = (wait, cancellationToken) =>
        {
            Waits.Add(wait);
            Time.Advance(wait);
            if (StopAfterWaits is { } stop && Waits.Count >= stop)
            {
                // Stands in for Ctrl+C: a following command stops at its next wait.
                _stop?.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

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
        Version = CliVersion,
        RunProcess = Docker.RunAsync,
        IsPortFree = port => !BusyPorts.Contains(port),
        OpenStandardOutput = () => Stdout?.Invoke() ?? new KeepOpenStream(OutBytes),
        OpenStandardInput = () => Stdin ?? new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Input)),
    };

    /// <summary>Standard output as a stream of its own (spec 0072, a closed pipe); <see cref="OutBytes"/> when unset.</summary>
    public Func<Stream>? Stdout { get; set; }

    /// <summary>Standard input as bytes (spec 0072); <see cref="Input"/> as UTF-8 when unset.</summary>
    public Stream? Stdin { get; set; }

    /// <summary>Stops the run (as Ctrl+C would) after this long.</summary>
    public TimeSpan? InterruptAfter { get; set; }

    /// <summary>Stops the run (as Ctrl+C would) once the CLI has waited this many times in all.</summary>
    public int? StopAfterWaits { get; set; }

    /// <summary>Bytes the CLI wrote to standard output as bytes (<c>storage cp ... -</c>).</summary>
    public MemoryStream OutBytes { get; } = new();

    private CancellationTokenSource? _stop;

    /// <summary>Stops the run now, as Ctrl+C would (from inside a fake answer).</summary>
    public void Interrupt() => _stop?.Cancel();

    public async Task<int> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _stop = stop;
        if (InterruptAfter is { } after)
        {
            stop.CancelAfter(after);
        }
        var host = Host(output, error);
        var code = await Cli.RunAsync(args, host, stop.Token, handleCtrlC: false);
        Out = output.ToString();
        Error = error.ToString();
        return Api.Unscripted is { } missing ? throw new InvalidOperationException(missing) : code;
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

    /// <summary>The path of the database list orvano plan, apply and pull read (spec 0094, AC-23).</summary>
    public const string DatabaseList = "/v1/db/databases?limit=100";

    /// <summary>A database list page (spec 0094): <c>default</c>, then each of <paramref name="names"/>.</summary>
    public static string Databases(params string[] names) =>
        Page([Database("default", isDefault: true), .. names.Select(n => Database(n))]);

    /// <summary>One database as the list answers it.</summary>
    public static string Database(string name, bool isDefault = false) =>
        $$"""{"id":"dbs_01jf00000000000000000000{{name.Length:00}}","name":"{{name}}","type":"postgres","default":{{(isDefault ? "true" : "false")}},"table_count":0,"created_at":"2026-12-08T12:00:00Z"}""";

    public static string DryRun(string result, int status = 201) => $$"""{"dry_run":true,"status":{{status}},"result":{{result}},"effects":[]}""";
}

/// <summary>A stream over a buffer that a command may dispose without losing what it wrote.</summary>
internal sealed class KeepOpenStream(MemoryStream inner) : Stream
{
    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
}
