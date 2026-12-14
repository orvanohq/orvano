using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Orvano.SdkTestServer;

/// <summary>
/// <c>Orvano.Host</c> as a child process on a free loopback port (spec 0020, "Test server, step by step", steps 3 and 4).
/// Its output goes to the log file; stopping kills its whole process tree.
/// </summary>
internal sealed class HostProcess : IAsyncDisposable
{
    private const string HostProject = "server/src/Orvano.Host";
    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private readonly Process _process;
    private readonly StreamWriter _log;

    private HostProcess(Process process, StreamWriter log, Uri url, string setupToken)
    {
        _process = process;
        _log = log;
        Url = url;
        SetupToken = setupToken;
    }

    /// <summary>The host's own address, such as <c>http://127.0.0.1:55002</c>.</summary>
    public Uri Url { get; }

    /// <summary>The setup token this run pinned.</summary>
    public string SetupToken { get; }

    /// <summary>Whether the host has exited.</summary>
    public bool HasExited => _process.HasExited;

    /// <summary>Builds the host in Release.</summary>
    public static async Task BuildAsync(string root, string logFile, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "build", HostProject, "-c", "Release", "-nologo", "-v", "quiet" })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet could not be started.");
        await using var log = new StreamWriter(logFile, append: true);
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        await log.WriteAsync(await output);
        await log.WriteAsync(await errors);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"dotnet build {HostProject} failed with exit code {process.ExitCode}; see {logFile}.");
        }
    }

    /// <summary>Starts the built host against <paramref name="connectionString"/> with fresh secrets.</summary>
    public static HostProcess Start(string root, string connectionString, string logFile, IReadOnlyDictionary<string, string> more)
    {
        var port = FreePort();
        var url = new Uri($"http://127.0.0.1:{port}");
        var setupToken = NewSetupToken();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var argument in new[] { "run", "--project", HostProject, "--no-build", "-c", "Release", "--no-launch-profile" })
        {
            start.ArgumentList.Add(argument);
        }

        var environment = new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = url.ToString().TrimEnd('/'),
            ["Api__PublicUrl"] = url.ToString().TrimEnd('/'),
            // Spec 0081: a sites host on the same port, as the AppHost gives one, so the skills eval can deploy a site
            // and request it with a Host header naming <site>.sites.localhost.
            ["Sites__BaseUrl"] = $"http://sites.localhost:{port}",
            ["ConnectionStrings__orvano"] = connectionString,
            ["Secrets__MasterKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Auth__SetupToken"] = setupToken,
            // Nothing in sign in, sessions or email calls the executor, and /readyz does not probe it.
            ["Executor__BaseUrl"] = "http://orvano-executor:8080",
            ["Executor__Token"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Api__RateLimits__Enabled"] = "false",
            ["Auth__BreachedPasswords__Enabled"] = "false",
            ["Auth__Limits__Enabled"] = "false",
            ["Auth__UserSessions__RefreshReuseGrace"] = "00:00:00",
            ["Logging__LogLevel__Npgsql"] = "Warning",
        };
        foreach (var (key, value) in more)
        {
            environment[key] = value;
        }

        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }

        var log = new StreamWriter(logFile, append: true) { AutoFlush = true };
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Write(log, e.Data);
        process.ErrorDataReceived += (_, e) => Write(log, e.Data);
        if (!process.Start())
        {
            throw new InvalidOperationException("dotnet run could not start the host.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new HostProcess(process, log, url, setupToken);
    }

    /// <summary>Polls <c>/readyz</c> until it answers 200, the host exits, or <paramref name="limit"/> passes.</summary>
    public async Task WaitUntilReadyAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        using var client = new HttpClient { BaseAddress = Url, Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTimeOffset.UtcNow + limit;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (HasExited)
            {
                throw new InvalidOperationException($"The host exited with code {_process.ExitCode} before it was ready.");
            }

            try
            {
                using var response = await client.GetAsync(new Uri("/readyz", UriKind.Relative), cancellationToken);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // One slow probe.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        throw new TimeoutException($"/readyz did not answer 200 within {limit.TotalSeconds} seconds.");
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }

        _process.Dispose();
        await _log.DisposeAsync();
    }

    private static void Write(StreamWriter log, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (log)
        {
            log.WriteLine(line);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>A setup token in the pinned format: Crockford base32, upper case, 8 groups of 4 joined by <c>-</c>.</summary>
    private static string NewSetupToken() =>
        string.Join('-', Enumerable.Range(0, 8).Select(_ => new string([.. Enumerable.Range(0, 4).Select(_ => Crockford[RandomNumberGenerator.GetInt32(Crockford.Length)])])));
}
