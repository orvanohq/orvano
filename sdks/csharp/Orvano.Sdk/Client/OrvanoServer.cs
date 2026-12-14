namespace Orvano.Sdk;

/// <summary>
/// The Orvano client for server side .NET holding a server key or an agent token (spec 0073): every client and
/// server group of the API as a property, such as <c>User</c> and <c>Row</c>, and <see cref="Db"/> for typed queries.
/// It keeps no user session; <c>User.CreateSessionAsync</c> hands the tokens to you. Never ship a server key in an
/// app or a browser.
/// </summary>
public sealed class OrvanoServer : ServerServices, IDisposable
{
    private readonly HttpTransport _transport;

    /// <summary>Checks <paramref name="options"/> (spec 0073, AC-5) and builds the client. Nothing is sent yet.</summary>
    /// <param name="options">Where Orvano is, the project and the credential.</param>
    /// <exception cref="ArgumentException">An option is missing or malformed. The message never repeats a key or token.</exception>
    public OrvanoServer(OrvanoServerOptions options)
        : this(Build(options, TransportSeams.Default))
    {
    }

    private OrvanoServer(HttpTransport transport)
        : base(transport)
    {
        _transport = transport;
        Db = new OrvanoDb(Row);
    }

    /// <summary>Chained queries on the project's tables: <c>Db.From("posts")</c> on JSON rows, or <c>Db.Table(Tables.Posts)</c> typed by <c>orvano types --lang cs</c>.</summary>
    public OrvanoDb Db { get; }

    /// <summary>The Orvano server, with no trailing <c>/</c>.</summary>
    public string Url => _transport.Endpoint;

    /// <summary>The project every project call names.</summary>
    public string Project => _transport.Project;

    /// <summary>Builds a client with test seams. Not public.</summary>
    internal static OrvanoServer Create(OrvanoServerOptions options, TransportSeams seams) => new(Build(options, seams));

    private static HttpTransport Build(OrvanoServerOptions options, TransportSeams seams)
    {
        ArgumentNullException.ThrowIfNull(options);
        var url = Validation.CheckUrl(options.Url, options.AllowInsecureHttp);
        var project = Validation.CheckProject(options.Project);
        var secret = Validation.CheckCredential(options.ApiKey, options.AgentToken);
        var timeout = Validation.CheckTimeout(options.Timeout);
        var attempts = Validation.CheckMaxAttempts(options.MaxAttempts);
        return new HttpTransport(url, project, secret, options.HttpClient, timeout, attempts, seams);
    }

    /// <summary>Disposes the <see cref="HttpClient"/> the SDK made; one you gave it stays yours. A call afterwards throws <see cref="ObjectDisposedException"/>.</summary>
    public void Dispose() => _transport.Dispose();
}
