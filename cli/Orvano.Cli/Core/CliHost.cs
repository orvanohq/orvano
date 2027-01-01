using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Orvano.Cli.Core;

/// <summary>
/// Everything the CLI takes from the machine it runs on: the streams, the environment, the clock, the network and the
/// browser. <see cref="Real"/> is the process; tests build one over buffers, a temp folder and a fake handler.
/// </summary>
internal sealed record CliHost
{
    public required TextWriter Out { get; init; }

    public required TextWriter Error { get; init; }

    public required TextReader In { get; init; }

    /// <summary>Whether stdin is a terminal (not redirected). A redirected stdin makes the CLI non interactive (AC-9).</summary>
    public required bool InputIsTerminal { get; init; }

    /// <summary>Whether stdout is a terminal (not redirected): a body printed there ends its line, and one in a pipe or a file stays as it is.</summary>
    public bool OutputIsTerminal { get; init; }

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

    // ---- Spec 0089: what orvano server init reads from the machine ---------------------------------------------

    /// <summary>
    /// Reads one line from stdin with no echo, for a password prompt already written to stderr; <see langword="null"/>
    /// at the end of input. Tests read <see cref="In"/>.
    /// </summary>
    public Func<string?> ReadSecret { get; init; } = () => null;

    /// <summary>The operating system, as the <c>User-Agent</c> names it: <c>linux</c>, <c>macos</c>, <c>windows</c>.</summary>
    public string Os { get; init; } = OsName();

    /// <summary>Whether the process runs as root (or elevated on Windows).</summary>
    public Func<bool> IsRoot { get; init; } = () => false;

    /// <summary>The CPUs this process may use.</summary>
    public int ProcessorCount { get; init; } = Environment.ProcessorCount;

    /// <summary>The machine's memory in bytes (<c>MemTotal</c> of <c>/proc/meminfo</c>); <see langword="null"/> when unknown.</summary>
    public Func<long?> MemoryBytes { get; init; } = () => null;

    /// <summary>The bytes free to this user on the file system holding a path that exists; <see langword="null"/> when unknown.</summary>
    public Func<string, long?> FreeBytes { get; init; } = _ => null;

    /// <summary>The IPv4 addresses of this machine's network interfaces.</summary>
    public Func<IReadOnlyList<IPAddress>> InterfaceAddresses { get; init; } = () => [];

    /// <summary>
    /// Whether a port can be bound on every address, IPv4 and IPv6 (TCP, or UDP when the flag says so). An address
    /// family the kernel does not support counts as free.
    /// </summary>
    public Func<int, bool, bool> CanBind { get; init; } = (_, _) => true;

    /// <summary>The addresses a name resolves to; none when it has no record.</summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> ResolveHost { get; init; } = (_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([]);

    /// <summary>
    /// A TLS handshake with an address under an SNI name, the chain checked against the system's roots and the name;
    /// answers <see langword="null"/> when it all holds, or why not.
    /// </summary>
    public Func<IPEndPoint, string, CancellationToken, Task<string?>> CheckTls { get; init; } = (_, _, _) => Task.FromResult<string?>("no TLS here");

    /// <summary>
    /// The handler for calls to a container's own address on a Docker network (spec 0089, AC-12): no proxy, no
    /// redirects, no cookie jar. <see langword="null"/> uses <see cref="Handler"/>.
    /// </summary>
    public HttpMessageHandler? DirectHandler { get; init; }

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
        OutputIsTerminal = !Console.IsOutputRedirected,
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
        ReadSecret = MachineProbe.ReadSecret,
        IsRoot = () => Environment.IsPrivilegedProcess,
        MemoryBytes = MachineProbe.MemoryBytes,
        FreeBytes = MachineProbe.FreeBytes,
        InterfaceAddresses = MachineProbe.InterfaceAddresses,
        CanBind = MachineProbe.CanBind,
        ResolveHost = MachineProbe.ResolveAsync,
        CheckTls = MachineProbe.CheckTlsAsync,
        DirectHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, PooledConnectionLifetime = TimeSpan.FromMinutes(1) },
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
