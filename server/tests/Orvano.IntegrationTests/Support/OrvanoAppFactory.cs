using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;

namespace Orvano.IntegrationTests;

/// <summary>
/// Starts the real <c>orvano</c> host in memory with the given settings. An empty value counts as missing,
/// so a variable set on the machine running the tests cannot hide a missing setting. Every client checks each
/// <c>/v1</c> exchange against this host's contract (spec 0007, "The response check"). The event pipeline's hosted
/// service is left out unless <paramref name="withPipeline"/> is set, so a test finds its rows in the outbox and drives
/// the pipeline's steps by hand (spec 0008, "Test support"). When it is disposed it runs the audit coverage check
/// (spec 0014, AC-10): an event this host saw written with no audit row fails the test, unless
/// <see cref="AuditCoverage.Skip"/> was called.
/// </summary>
public sealed class OrvanoAppFactory(
    string? connectionString,
    string? executorBaseUrl = OrvanoAppFactory.ExecutorBaseUrl,
    string? consoleRootPath = null,
    IReadOnlyDictionary<string, string>? settings = null,
    Action<IServiceCollection>? configureServices = null,
    bool withPipeline = false)
    : WebApplicationFactory<Program>
{
    public const string ExecutorBaseUrl = "http://orvano-executor:8080";

    /// <summary>The <c>Executor:Token</c> every test host gets unless a test sets its own (spec 0053).</summary>
    public const string TestExecutorToken = "test-executor-token-0123456789abcdefghijklmnop";

    /// <summary>The <c>Api:PublicUrl</c> every test host gets unless a test sets its own (spec 0024).</summary>
    public const string TestPublicUrl = "https://orvano.test";

    private static readonly TimeSpan ReadyWithin = TimeSpan.FromSeconds(60);

    private HostWatch? _watch;

    private bool _coverageChecked;

    /// <summary>
    /// The <c>Storage:RootPath</c> this host keeps file bytes under (spec 0041): a fresh temporary folder per factory,
    /// deleted on dispose, unless the test sets its own.
    /// </summary>
    public string StorageRoot { get; } = settings is not null && settings.TryGetValue("Storage:RootPath", out var root)
        ? root
        : Path.Combine(Path.GetTempPath(), "orvano-storage-tests", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// The <c>Functions:SourcePath</c> this host keeps build sources under (spec 0055): a fresh temporary folder per
    /// factory, deleted on dispose, unless the test sets its own.
    /// </summary>
    public string FunctionsRoot { get; } = settings is not null && settings.TryGetValue("Functions:SourcePath", out var functions)
        ? functions
        : Path.Combine(Path.GetTempPath(), "orvano-functions-tests", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// The <c>Sites:RootPath</c> this host keeps site files under (spec 0076): a fresh temporary folder per factory,
    /// deleted on dispose, unless the test sets its own.
    /// </summary>
    public string SitesRoot { get; } = settings is not null && settings.TryGetValue("Sites:RootPath", out var sites)
        ? sites
        : Path.Combine(Path.GetTempPath(), "orvano-sites-tests", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// The <c>Backups:LocalPath</c> this host writes backups under (spec 0092): a fresh temporary folder per factory,
    /// deleted on dispose, unless the test sets its own.
    /// </summary>
    public string BackupsRoot { get; } = settings is not null && settings.TryGetValue("Backups:LocalPath", out var backups)
        ? backups
        : Path.Combine(Path.GetTempPath(), "orvano-backups-tests", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// The <c>Backups:PgToolsPath</c> test hosts use: <c>tools/pgtools-docker</c>, whose <c>pg_dump</c> and <c>pg_restore</c>
    /// run the official Postgres 17 image (spec 0092, AC-8).
    /// </summary>
    public static string TestPgToolsPath => Path.Combine(ContractCases.RepoRoot, "tools", "pgtools-docker");

    /// <summary>The <c>Sites:BaseUrl</c> test hosts serve sites under unless a test sets its own (spec 0076).</summary>
    public const string TestSitesBaseUrl = "http://sites.test.localhost";

    /// <summary>
    /// The S3 bucket this host keeps file bytes in (spec 0047), or <see langword="null"/> on the local backend: set when
    /// the test sets <c>Storage:Backend</c> to <c>s3</c>, or when <c>ORVANO_TEST_STORAGE=s3</c> and it sets none.
    /// </summary>
    public string? S3Bucket { get; private set; }

    /// <summary>Why the audit coverage check is off for this host, or <see langword="null"/> while it is on.</summary>
    internal string? AuditCoverageSkipped { get; set; }

    /// <summary>A new random master key: base64 of 32 random bytes, as <c>openssl rand -base64 32</c> prints it.</summary>
    public static string NewMasterKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    /// <summary>Every log entry the host wrote, for tests that check startup messages.</summary>
    public RecordingLoggerProvider Logs { get; } = new();

    /// <summary>
    /// The address clients use when the host runs on Kestrel (spec 0093): the main address the test bound, instead of
    /// the in memory server's <c>http://localhost</c>.
    /// </summary>
    public Uri? KestrelAddress { get; set; }

    /// <summary>A client with the redirect and cookie handlers it has always had, and the response check closest to the server.</summary>
    public new HttpClient CreateClient() => CreateClient(new WebApplicationFactoryClientOptions());

    /// <inheritdoc cref="CreateClient()" />
    public new HttpClient CreateClient(WebApplicationFactoryClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var handlers = new List<DelegatingHandler>();
        if (options.AllowAutoRedirect)
        {
            handlers.Add(new RedirectHandler(options.MaxAutomaticRedirections));
        }

        if (options.HandleCookies)
        {
            handlers.Add(new CookieContainerHandler());
        }

        handlers.Add(new ContractCheckingHandler(() => StrictContract.Value));
        var baseAddress = KestrelAddress is { } kestrel && options.BaseAddress == new WebApplicationFactoryClientOptions().BaseAddress ? kestrel : options.BaseAddress;
        return CreateDefaultClient(baseAddress, [.. handlers]);
    }

    /// <summary>This host's contract, built once on first use, as the response check's strict copy.</summary>
    internal Lazy<Task<JsonObject>> StrictContract => field ??= new Lazy<Task<JsonObject>>(async () =>
    {
        var documents = await Services.GetRequiredService<ContractBuilder>().BuildAsync(CancellationToken.None);
        return ContractChecker.Strict(documents.OpenApi);
    });

    /// <summary>Starts the host and waits until the database startup steps have finished.</summary>
    public async Task<OrvanoAppFactory> StartAsync(CancellationToken cancellationToken)
    {
        var readiness = Services.GetRequiredService<DatabaseReadiness>();
        var stopping = Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
        timeout.CancelAfter(ReadyWithin);
        try
        {
            await readiness.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var errors = string.Join(Environment.NewLine, Logs.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => $"{e.Level}: {e.Message} {e.Exception}"));
            Assert.Fail($"The database did not become ready.{Environment.NewLine}{errors}");
        }

        // The audit coverage snapshot is taken once the database is ready; wait for it, so nothing the test writes next
        // can land in it by a race.
        if (_watch?.Snapshot is { } snapshot)
        {
            await snapshot.WaitAsync(cancellationToken);
        }

        return this;
    }

    /// <summary>
    /// Starts the host expecting a setting to fail validation, and returns that error, or null when there was none.
    /// A host that fails this fast can be disposed before <see cref="WebApplicationFactory{TEntryPoint}"/> reads its
    /// services, which surfaces as <see cref="ObjectDisposedException"/> instead. The host has logged the real error by
    /// then ("Hosting failed to start"), so the recorded logs are searched too.
    /// </summary>
    public OptionsValidationException? StartupValidationFailure()
    {
        var exception = Record.Exception(() => CreateClient());
        return FindValidation(exception) ?? Logs.Entries.Select(entry => FindValidation(entry.Exception)).FirstOrDefault(found => found is not null);
    }

    /// <summary>
    /// The host's database readiness, read while its hosted services were created, before any of them started. Use it
    /// after <see cref="WaitForStopAsync"/>, when the host may already be disposed.
    /// </summary>
    public DatabaseReadiness Readiness => _watch?.Readiness ?? throw new InvalidOperationException("The host has not been built yet.");

    /// <summary>
    /// Starts the host if it has not started, and waits until it stops on its own, as it does after a fatal startup
    /// failure. A failure that fast can stop and dispose the host before <see cref="WebApplicationFactory{TEntryPoint}"/>
    /// reads its services, which surfaces as <see cref="ObjectDisposedException"/>; the stopping token was read before
    /// the host started, so it still tells whether the host stopped. Read the services only once: after that exception
    /// another read would build a second host.
    /// </summary>
    public async Task WaitForStopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _ = Services;
        }
        catch (ObjectDisposedException) when (_watch is { Stopping.IsCancellationRequested: true })
        {
            // The host failed, stopped and was disposed before WebApplicationFactory read its services.
        }

        var stopping = _watch?.Stopping ?? throw new InvalidOperationException("The host has not been built yet.");
        await Task.Delay(ReadyWithin, stopping).ContinueWith(_ => { }, cancellationToken, TaskContinuationOptions.None, TaskScheduler.Default);
        Assert.True(stopping.IsCancellationRequested, "The host did not stop.");
    }

    /// <summary>
    /// Runs the audit coverage check, then disposes the host as before. A missing audit row throws after the host is
    /// gone, which fails the test; <c>Dispose</c> runs this same path.
    /// </summary>
    public override async ValueTask DisposeAsync()
    {
        List<string>? missing = null;
        if (!_coverageChecked)
        {
            _coverageChecked = true;
            missing = await CheckAuditCoverageAsync();
        }

        await base.DisposeAsync();
        if (settings?.ContainsKey("Storage:RootPath") != true)
        {
            try
            {
                Directory.Delete(StorageRoot, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // The host never wrote a file.
            }
        }

        if (settings?.ContainsKey("Functions:SourcePath") != true)
        {
            try
            {
                Directory.Delete(FunctionsRoot, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // The host never started.
            }
        }

        if (settings?.ContainsKey("Sites:RootPath") != true)
        {
            try
            {
                Directory.Delete(SitesRoot, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // The host never started.
            }
        }

        if (settings?.ContainsKey("Backups:LocalPath") != true)
        {
            try
            {
                Directory.Delete(BackupsRoot, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // The host never started.
            }
        }

        if (missing is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"These events were written with no audit row of the same action and time (spec 0014, AC-10): {string.Join(", ", missing)}. " +
                "Write the audit row in the event's transaction, or call AuditCoverage.Skip with a reason.");
        }
    }

    private async Task<List<string>?> CheckAuditCoverageAsync()
    {
        // A host whose database never became ready wrote nothing, and its snapshot waits until the host stops, so it is
        // never awaited here.
        if (AuditCoverageSkipped is not null || _watch is not { Snapshot: { } snapshot, Readiness.IsReady: true } || string.IsNullOrEmpty(connectionString))
        {
            return null;
        }

        try
        {
            var ids = await snapshot.WaitAsync(TimeSpan.FromSeconds(30));
            return await AuditCoverage.FindMissingAsync(connectionString, ids, CancellationToken.None);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or TimeoutException or NpgsqlException)
        {
            // The database went away during the test (a stopped container): nothing can be checked.
            return null;
        }
    }

    private static OptionsValidationException? FindValidation(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OptionsValidationException validation)
            {
                return validation;
            }

            if (current is AggregateException aggregate && aggregate.InnerExceptions.Select(FindValidation).FirstOrDefault(found => found is not null) is { } inner)
            {
                return inner;
            }
        }

        return null;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:orvano", connectionString ?? string.Empty);
        builder.UseSetting("Executor:BaseUrl", executorBaseUrl ?? string.Empty);
        builder.UseSetting("Executor:Token", TestExecutorToken);
        if (consoleRootPath is not null)
        {
            builder.UseSetting("Console:RootPath", consoleRootPath);
        }

        // A fresh random master key per factory (spec 0009), unless the test sets the key or its file itself: pass
        // Secrets:MasterKey as "" for no key, or a keyring of its own to play a restart with other keys.
        var given = settings ?? new Dictionary<string, string>();
        if (!given.ContainsKey("Secrets:MasterKey") && !given.ContainsKey("Secrets:MasterKeyFile"))
        {
            builder.UseSetting("Secrets:MasterKey", NewMasterKey());
        }

        // Spec 0018: tests never reach Pwned Passwords. A breach test turns the check on and installs a fake handler.
        if (!given.ContainsKey("Auth:BreachedPasswords:Enabled"))
        {
            builder.UseSetting("Auth:BreachedPasswords:Enabled", "false");
        }

        // Spec 0026: tests sign in hundreds of times from one address. A limits test turns them on.
        if (!given.ContainsKey("Auth:Limits:Enabled"))
        {
            builder.UseSetting("Auth:Limits:Enabled", "false");
        }

        // Spec 0024: every link starts with the public URL, never the request's host.
        if (!given.ContainsKey("Api:PublicUrl"))
        {
            builder.UseSetting("Api:PublicUrl", TestPublicUrl);
        }

        // Spec 0041: each host keeps its file bytes in its own temporary folder.
        if (!given.ContainsKey("Storage:RootPath"))
        {
            builder.UseSetting("Storage:RootPath", StorageRoot);
        }

        // Spec 0055: and its build sources in another.
        if (!given.ContainsKey("Functions:SourcePath"))
        {
            builder.UseSetting("Functions:SourcePath", FunctionsRoot);
        }

        // Spec 0076: and its site files in a third, with sites served under a .localhost domain.
        if (!given.ContainsKey("Sites:RootPath"))
        {
            builder.UseSetting("Sites:RootPath", SitesRoot);
        }

        // Spec 0092: and its backups in a fourth, made with the Docker wrapped Postgres 17 tools.
        if (!given.ContainsKey("Backups:LocalPath"))
        {
            builder.UseSetting("Backups:LocalPath", BackupsRoot);
        }

        if (!given.ContainsKey("Backups:PgToolsPath"))
        {
            builder.UseSetting("Backups:PgToolsPath", TestPgToolsPath);
        }

        if (!given.ContainsKey("Sites:BaseUrl"))
        {
            builder.UseSetting("Sites:BaseUrl", TestSitesBaseUrl);
        }

        // Spec 0083: test domains end in .test, a special use name.
        if (!given.ContainsKey("Sites:Domains:AllowLocalNames"))
        {
            builder.UseSetting("Sites:Domains:AllowLocalNames", "true");
        }

        // Spec 0047: test hosts reuse databases with fresh folders and buckets, so the startup sample check is off
        // unless a test turns it on. With ORVANO_TEST_STORAGE=s3 a host that names no backend uses the test S3 server.
        if (!given.ContainsKey("Storage:AllowMissingFiles"))
        {
            builder.UseSetting("Storage:AllowMissingFiles", "true");
        }

        // Spec 0054: project SMTP settings point at a Mailpit on a loopback or private address, so the private host
        // guard is off unless a test turns it on.
        if (!given.ContainsKey("Email:Smtp:AllowPrivateHosts"))
        {
            builder.UseSetting("Email:Smtp:AllowPrivateHosts", "true");
        }

        // Spec 0101, AC-3: no test asks a real resolver for the server's own names, unless it is about them.
        if (!given.ContainsKey("Outbound:OwnAddresses"))
        {
            builder.UseSetting("Outbound:OwnAddresses", "192.0.2.10");
        }

        // Spec 0057: webhook tests receive on a loopback http listener, so loopback and http are allowed unless a test
        // sets its own guard (the SSRF tests set an empty allow list).
        if (!given.ContainsKey("Webhooks:AllowPrivateRanges"))
        {
            builder.UseSetting("Webhooks:AllowPrivateRanges", "127.0.0.0/8,::1/128");
        }

        if (!given.ContainsKey("Webhooks:AllowHttp"))
        {
            // Startup refuses it with no private range and a public address that is not loopback (spec 0101, AC-13).
            builder.UseSetting("Webhooks:AllowHttp", given.GetValueOrDefault("Webhooks:AllowPrivateRanges") is "" ? "false" : "true");
        }

        if (given.TryGetValue("Storage:Backend", out var backend))
        {
            S3Bucket = backend == "s3" && given.TryGetValue("Storage:S3:Bucket", out var bucket) ? bucket : null;
        }
        else if (S3TestServer.Enabled)
        {
            S3Bucket = S3TestServer.BucketFor(StorageRoot);
            S3TestServer.CreateBucketAsync(S3Bucket).GetAwaiter().GetResult();
            foreach (var (key, value) in S3TestServer.SettingsAsync(S3Bucket).GetAwaiter().GetResult())
            {
                builder.UseSetting(key, value);
            }
        }

        foreach (var (key, value) in given)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureLogging(logging => logging.AddProvider(Logs));
        builder.ConfigureServices(services =>
        {
            services.AddHostedService(provider => _watch = new HostWatch(provider, connectionString));
            if (!withPipeline)
            {
                // The realtime dispatcher (spec 0042) follows the log like the pipeline, so it runs only with it.
                foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)
                    && (d.ImplementationType == typeof(PipelineHost) || d.ImplementationType == typeof(Orvano.Modules.Realtime.Dispatch.RealtimeDispatcherService))).ToList())
                {
                    services.Remove(descriptor);
                }
            }

            // Spec 0082: the site log loop would call the executor every 10 seconds, which test hosts do not run; a test
            // drains with SiteLogPump.DrainOnceAsync, or adds SiteLogPumpHost back to watch the loop itself.
            foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType == typeof(Orvano.Modules.Sites.Serving.SiteLogPumpHost)).ToList())
            {
                services.Remove(descriptor);
            }

            // Spec 0083: a test host asks no real resolver; its DNS has no records unless a test publishes one
            // (DomainsTestSupport), and DomainDnsTests puts the real DomainDns back against its own DNS server.
            services.AddSingleton<Orvano.Modules.Sites.Domains.IDomainDns>(new FakeDomainDns());

            configureServices?.Invoke(services);
        });
    }

    /// <summary>
    /// Reads what a test needs after a fatal startup failure while the host creates its hosted services, which happens
    /// before any of them starts, so before the database startup steps can fail and the host can be disposed.
    /// </summary>
    private sealed class HostWatch(IServiceProvider services, string? ownerConnectionString) : IHostedService
    {
        public DatabaseReadiness Readiness { get; } = services.GetRequiredService<DatabaseReadiness>();

        public CancellationToken Stopping { get; } = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        /// <summary>The audit coverage start snapshot: the events already there once the database is ready.</summary>
        public Task<Guid[]>? Snapshot { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(ownerConnectionString))
            {
                Snapshot = SnapshotAsync(ownerConnectionString);
            }

            return Task.CompletedTask;
        }

        private async Task<Guid[]> SnapshotAsync(string owner)
        {
            await Readiness.WaitAsync(Stopping);
            return await AuditCoverage.SnapshotAsync(owner, Stopping);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
