using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Orvano.Cli.Core;

/// <summary>
/// Everything the CLI takes from the machine it runs on: the streams, the environment, the clock, the network and the
/// browser. <see cref="Real"/> is the process; tests build one over buffers, a temp folder and a fake handler.
/// </summary>
internal sealed class CliHost
{
    public required TextWriter Out { get; init; }

    public required TextWriter Error { get; init; }

    public required TextReader In { get; init; }

    /// <summary>Whether stdin is a terminal (not redirected). A redirected stdin makes the CLI non interactive (AC-9).</summary>
    public required bool InputIsTerminal { get; init; }

    public required Func<string, string?> GetEnvironment { get; init; }

    public required string WorkingDirectory { get; init; }

    public required string HomeDirectory { get; init; }

    public required string MachineName { get; init; }

    public required TimeProvider Time { get; init; }

    /// <summary>Waits; tests replace it so a poll loop runs at once.</summary>
    public required Func<TimeSpan, CancellationToken, Task> Delay { get; init; }

    /// <summary>The handler every request goes through. Not disposed by the CLI.</summary>
    public required HttpMessageHandler Handler { get; init; }

    /// <summary>Opens a URL in the browser; answers whether the launch started. Never runs a shell.</summary>
    public required Func<string, bool> OpenBrowser { get; init; }

    /// <summary>A random wait of 0 to 1 second added to each poll, so many CLIs do not poll in step.</summary>
    public required Func<TimeSpan> Jitter { get; init; }

    public required Func<string> NewIdempotencyKey { get; init; }

    /// <summary>
    /// Runs a program with an argument list, never a shell (spec 0059: <c>docker</c>). Tests replace it with a fake
    /// <c>docker</c>; a host that does not set it refuses every run.
    /// </summary>
    public Func<ProcessRun, CancellationToken, Task<ProcessResult>> RunProcess { get; init; } = (_, _) =>
        throw new InvalidOperationException("This CLI host runs no programs.");

    /// <summary>Opens stdout for bytes (spec 0070: <c>storage cp &lt;bucket&gt;:&lt;path&gt; -</c>). Tests replace it with a buffer.</summary>
    public Func<Stream> OpenStandardOutput { get; init; } = Console.OpenStandardOutput;

    /// <summary>Opens stdin for bytes (spec 0072: <c>orvano mcp</c> reads JSON-RPC lines as UTF-8). Tests replace it with a pipe.</summary>
    public Func<Stream> OpenStandardInput { get; init; } = Console.OpenStandardInput;

    /// <summary>Whether nothing listens on this TCP port of <c>127.0.0.1</c> (spec 0059, AC-2).</summary>
    public Func<int, bool> IsPortFree { get; init; } = _ => true;

    /// <summary>Whether to apply Unix file modes (owner only credentials). False on Windows.</summary>
    public bool UnixModes { get; init; } = !OperatingSystem.IsWindows();

    /// <summary>The product version, as <c>orvano --version</c> prints it.</summary>
    public string Version { get; init; } = ProductVersion();

    /// <summary>The <c>User-Agent</c> every request carries (AC-18).</summary>
    public string UserAgent => $"orvano-cli/{Version} ({OsName()}; {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()})";

    public static CliHost Real() => new()
    {
        Out = Console.Out,
        Error = Console.Error,
        In = Console.In,
        InputIsTerminal = !Console.IsInputRedirected,
        GetEnvironment = Environment.GetEnvironmentVariable,
        WorkingDirectory = Directory.GetCurrentDirectory(),
        HomeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        MachineName = Environment.MachineName,
        Time = TimeProvider.System,
        Delay = (wait, cancellationToken) => Task.Delay(wait, cancellationToken),
        // No cookie jar: the CLI sends only tokens, and the one cookie it handles (spec 0059's seed) it sends itself.
        Handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) },
        OpenBrowser = Launch,
        Jitter = () => TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(0, 1001)),
        NewIdempotencyKey = () => Guid.NewGuid().ToString(),
        RunProcess = ProcessRunner.RunAsync,
        IsPortFree = ProcessRunner.IsPortFree,
    };

    private static string ProductVersion()
    {
        var version = typeof(CliHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }

    private static string OsName() =>
        OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "unknown";

    // Spec 0031, "Opening the browser": an argument list, never a shell; a failed launch is silent.
    private static bool Launch(string url)
    {
        var start = OperatingSystem.IsMacOS() ? new ProcessStartInfo("open")
            : OperatingSystem.IsWindows() ? new ProcessStartInfo("rundll32")
            : new ProcessStartInfo("xdg-open");
        if (OperatingSystem.IsWindows())
        {
            start.ArgumentList.Add("url.dll,FileProtocolHandler");
        }

        start.ArgumentList.Add(url);
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        try
        {
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
