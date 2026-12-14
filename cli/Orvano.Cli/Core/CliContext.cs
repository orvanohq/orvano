using System.CommandLine;

namespace Orvano.Cli.Core;

/// <summary>A token a command will send, and where it came from (<c>env</c> or <c>stored</c>).</summary>
internal sealed record Credential(string Token, string Source, StoredCredential? Stored)
{
    /// <summary>Whether this is an agent token (<c>ora_</c>, spec 0033) rather than a person's CLI login.</summary>
    public bool IsAgent => InstanceUrl.IsAgentToken(Token);
}

/// <summary>The global options every command takes (spec 0031, "Global options"), recursive on the root.</summary>
internal static class GlobalOptions
{
    public static readonly Option<bool> Json = new("--json") { Description = "Print the result as one JSON document on stdout, and errors as one JSON object on stderr.", Recursive = true };
    public static readonly Option<bool> DryRun = new("--dry-run") { Description = "Check everything, change nothing (locally or on the server).", Recursive = true };
    public static readonly Option<bool> NoInput = new("--no-input") { Description = "Never prompt and never open a browser.", Recursive = true };
    public static readonly Option<string?> Url = new("--url") { Description = "The Orvano instance, such as https://orvano.example.com. Overrides ORVANO_URL.", Recursive = true };
    public static readonly Option<string?> Project = new("--project") { Description = "The project, by ID (prj_...) or exact name. Overrides ORVANO_PROJECT.", Recursive = true };
}

/// <summary>
/// One run of one command: the host, the global options, the output, and the resolution rules for the instance URL,
/// the token and the project (spec 0031, "The CLI").
/// </summary>
internal sealed class CliContext
{
    private ProjectRoot? _root;
    private LinkFile? _link;
    private bool _linkRead;

    public CliContext(CliHost host, ParseResult parse)
    {
        Host = host;
        Json = parse.GetValue(GlobalOptions.Json);
        DryRun = parse.GetValue(GlobalOptions.DryRun);
        NoInput = parse.GetValue(GlobalOptions.NoInput);
        UrlFlag = parse.GetValue(GlobalOptions.Url);
        ProjectFlag = parse.GetValue(GlobalOptions.Project);
        Output = new Output(host, Json);
        Config = new ConfigStore(host, Output);
    }

    public CliHost Host { get; }

    public bool Json { get; }

    public bool DryRun { get; }

    public bool NoInput { get; }

    public string? UrlFlag { get; }

    public string? ProjectFlag { get; }

    public Output Output { get; }

    /// <summary>
    /// The exit code for a command that finished its work but must still report a failure without an error object,
    /// such as <c>functions invoke</c> when the function answered 400 or more (spec 0062, AC-20); unset means done.
    /// </summary>
    public int? ExitCode { get; set; }

    public ConfigStore Config { get; }

    /// <summary>Whether <c>CI</c> is set to anything but empty, <c>0</c> or <c>false</c>.</summary>
    public bool InCi => Env("CI") is { } ci && ci != "0" && !ci.Equals("false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Interactive unless <c>--no-input</c>, <c>CI</c> or a redirected stdin (AC-9). <c>--json</c> does not change it.</summary>
    public bool Interactive => !NoInput && !InCi && Host.InputIsTerminal;

    public ProjectRoot Root => _root ??= ProjectRoot.Find(Host.WorkingDirectory);

    /// <summary>
    /// Sets the project root for this run instead of searching upwards (spec 0079, AC-2: <c>init</c> works in the folder it
    /// is given). Call it before anything reads <see cref="Root"/> or <see cref="Link"/>.
    /// </summary>
    public void UseRoot(ProjectRoot root)
    {
        _root = root;
        _link = null;
        _linkRead = false;
    }

    public LinkFile? Link
    {
        get
        {
            if (!_linkRead)
            {
                _link = Root.ReadLink();
                _linkRead = true;
            }

            return _link;
        }
    }

    /// <summary>A variable's value, or <see langword="null"/> when it is unset or empty.</summary>
    public string? Env(string name) => Host.GetEnvironment(name) is { Length: > 0 } value ? value : null;

    /// <summary>
    /// The instance: <c>--url</c>, <c>ORVANO_URL</c>, the link file's <c>url</c>, then <c>default_url</c>; none is
    /// <c>cli.no_instance</c>. Each is normalized; a bad one stops the run.
    /// </summary>
    public Instance ResolveInstance()
    {
        if (UrlFlag is { Length: > 0 } flag)
        {
            return new Instance(InstanceUrl.Normalize(flag), UrlSource.Flag);
        }

        if (Env("ORVANO_URL") is { } env)
        {
            return new Instance(InstanceUrl.Normalize(env), UrlSource.Environment);
        }

        if (Link is { } link)
        {
            return new Instance(InstanceUrl.Normalize(link.Url), UrlSource.LinkFile);
        }

        if (Config.Load().DefaultUrl is { Length: > 0 } saved)
        {
            return new Instance(InstanceUrl.Normalize(saved), UrlSource.Default);
        }

        throw CliErrors.NoInstance();
    }

    /// <summary>
    /// The token: <c>ORVANO_TOKEN</c>, then the one saved for the instance URL; none is <c>cli.not_signed_in</c>. Both
    /// are checked against the CLI token shape before any call, and <c>ORVANO_TOKEN</c> is never sent to a URL that
    /// came only from the link file (AC-12). A saved token close to its end gets a notice.
    /// </summary>
    public Credential ResolveCredential(Instance instance)
    {
        if (Env("ORVANO_TOKEN") is { } env)
        {
            if (!InstanceUrl.IsCliToken(env))
            {
                throw CliErrors.TokenUnsupported("ORVANO_TOKEN");
            }

            if (instance.Source == UrlSource.LinkFile)
            {
                throw CliErrors.NoInstance(
                    "ORVANO_TOKEN is set, but the instance URL comes only from .orvano/link.json, which anyone who wrote this folder chose. Set ORVANO_URL (or pass --url) to the instance you trust.");
            }

            return new Credential(env, "env", null);
        }

        if (!Config.Load().Instances.TryGetValue(instance.Url, out var stored))
        {
            throw CliErrors.NotSignedIn(instance.Url);
        }

        if (!InstanceUrl.IsCliToken(stored.Token))
        {
            throw CliErrors.TokenUnsupported(Config.FilePath);
        }

        // An agent token lives hours, not months: it gets no expiry notice, and an ended one answers 401 (exit 3).
        if (!InstanceUrl.IsAgentToken(stored.Token) && stored.ExpiresAt is { } expires && expires - Host.Time.GetUtcNow() < TimeSpan.FromDays(7))
        {
            Output.Notice(expires <= Host.Time.GetUtcNow()
                ? $"Your CLI login for {instance.Url} has ended. Run orvano login to sign in again."
                : $"Your CLI login for {instance.Url} ends on {expires.UtcDateTime:yyyy-MM-dd}. Run orvano login before then.");
        }

        return new Credential(stored.Token, "stored", stored);
    }

    /// <summary>A client for the instance, sending <paramref name="credential"/> when given.</summary>
    public ApiClient Api(Instance instance, Credential? credential) => new(Host, instance.Url, credential?.Token);

    /// <summary>
    /// The project a command acts in: <c>--project</c>, <c>ORVANO_PROJECT</c>, then the link file when its URL is the
    /// instance in use; none is <c>cli.not_linked</c>. A <c>prj_</c> value is used as is; a name is matched exactly over
    /// every page of <c>project.list</c> (AC-14). With an agent token, <paramref name="agentToken"/> gets the token's own
    /// record (spec 0072 reads its ID and expiry from it).
    /// </summary>
    public async Task<ProjectRef> ResolveProjectAsync(ApiClient api, Instance instance, CancellationToken cancellationToken, Credential? credential = null,
        Action<CurrentAgentTokenBody>? agentToken = null)
    {
        var given = ProjectFlag is { Length: > 0 } flag ? flag : Env("ORVANO_PROJECT");
        if (credential?.IsAgent == true)
        {
            // Spec 0033, AC-23: an agent token acts in its own project; a different one named anywhere is a mistake.
            var current = await CurrentAgentAsync(api, cancellationToken).ConfigureAwait(false);
            agentToken?.Invoke(current);
            var named = given ?? (Link is { } own && SameUrl(own.Url, instance.Url) ? own.ProjectId : null);
            if (named is not null && named != current.Project.Id && named != current.Project.Name)
            {
                throw CliErrors.ProjectMismatch(named, current.Project.Id);
            }

            return new ProjectRef(current.Project.Id, current.Project.Name);
        }

        if (given is null)
        {
            if (Link is { } link && SameUrl(link.Url, instance.Url))
            {
                return new ProjectRef(link.ProjectId, link.ProjectName);
            }

            throw CliErrors.NotLinked();
        }

        return given.StartsWith("prj_", StringComparison.Ordinal)
            ? new ProjectRef(given, null)
            : FindByName(await ListProjectsAsync(api, cancellationToken).ConfigureAwait(false), given);
    }

    /// <summary>The project among <paramref name="projects"/> with exactly this name, or the errors of AC-14.</summary>
    public static ProjectRef FindByName(IReadOnlyList<ProjectBody> projects, string name)
    {
        var matches = projects.Where(p => string.Equals(p.Name, name, StringComparison.Ordinal)).ToList();
        return matches.Count switch
        {
            0 => throw CliErrors.ProjectNotFound(name),
            1 => new ProjectRef(matches[0].Id, matches[0].Name),
            _ => throw CliErrors.ProjectAmbiguous(name, matches.Select(m => m.Id)),
        };
    }

    /// <summary>The agent token the client sends, with its project (<c>agent_token.get_current</c>, spec 0033).</summary>
    public static Task<CurrentAgentTokenBody> CurrentAgentAsync(ApiClient api, CancellationToken cancellationToken) =>
        api.GetAsync("/v1/agent_token", CliJsonContext.Default.CurrentAgentTokenBody, cancellationToken);

    /// <summary>Every page of <c>project.list</c>.</summary>
    public static async Task<IReadOnlyList<ProjectBody>> ListProjectsAsync(ApiClient api, CancellationToken cancellationToken)
    {
        var all = new List<ProjectBody>();
        string? cursor = null;
        do
        {
            var page = await api.GetAsync(cursor is null ? "/v1/projects?limit=200" : $"/v1/projects?limit=200&cursor={Uri.EscapeDataString(cursor)}",
                CliJsonContext.Default.ProjectPage, cancellationToken).ConfigureAwait(false);
            all.AddRange(page.Data);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return all;
    }

    /// <summary>Reads one line from stdin for a prompt written to stderr; <see langword="null"/> at the end of input.</summary>
    public string? Ask(string prompt)
    {
        Output.Prompt(prompt);
        return Host.In.ReadLine();
    }

    /// <summary>Whether two instance URLs are the same once normalized (a broken one is never the same).</summary>
    public static bool SameUrl(string a, string b)
    {
        try
        {
            return InstanceUrl.Normalize(a) == InstanceUrl.Normalize(b);
        }
        catch (CliException)
        {
            return false;
        }
    }
}
