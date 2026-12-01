using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;

namespace Orvano.IntegrationTests;

/// <summary>
/// Starts the real <c>orvano</c> host in memory with the given settings. An empty value counts as missing,
/// so a variable set on the machine running the tests cannot hide a missing setting. Every client checks each
/// <c>/v1</c> exchange against this host's contract (spec 0007, "The response check"). The event pipeline's hosted
/// service is left out unless <paramref name="withPipeline"/> is set, so a test finds its rows in the outbox and drives
/// the pipeline's steps by hand (spec 0008, "Test support").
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

    private static readonly TimeSpan ReadyWithin = TimeSpan.FromSeconds(60);

    /// <summary>A new random master key: base64 of 32 random bytes, as <c>openssl rand -base64 32</c> prints it.</summary>
    public static string NewMasterKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    /// <summary>Every log entry the host wrote, for tests that check startup messages.</summary>
    public RecordingLoggerProvider Logs { get; } = new();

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
        return CreateDefaultClient(options.BaseAddress, [.. handlers]);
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

    /// <summary>Waits until the host stops on its own, as it does after a fatal startup failure.</summary>
    public async Task WaitForStopAsync(CancellationToken cancellationToken)
    {
        var stopping = Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        await Task.Delay(ReadyWithin, stopping).ContinueWith(_ => { }, cancellationToken, TaskContinuationOptions.None, TaskScheduler.Default);
        Assert.True(stopping.IsCancellationRequested, "The host did not stop.");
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

        foreach (var (key, value) in given)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureLogging(logging => logging.AddProvider(Logs));
        builder.ConfigureServices(services =>
        {
            if (!withPipeline)
            {
                foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(PipelineHost)).ToList())
                {
                    services.Remove(descriptor);
                }
            }

            configureServices?.Invoke(services);
        });
    }
}
