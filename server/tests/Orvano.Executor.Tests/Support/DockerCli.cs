using System.Diagnostics;
using System.Text.Json;

namespace Orvano.Executor.Tests.Support;

/// <summary>The docker command line, for what a test checks or cleans up outside the executor.</summary>
public static class DockerCli
{
    /// <summary>Runs docker and answers its exit code, standard output and standard error.</summary>
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] args)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("docker did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output, await error);
    }

    /// <summary>Runs docker and answers its output, or throws with its error.</summary>
    public static async Task<string> OutputAsync(params string[] args)
    {
        var (code, output, error) = await RunAsync(args);
        return code == 0 ? output : throw new InvalidOperationException($"docker {string.Join(' ', args)} exited {code}: {error}");
    }

    /// <summary>The first object of <c>docker inspect</c>.</summary>
    public static async Task<JsonElement> InspectAsync(params string[] args)
    {
        using var document = JsonDocument.Parse(await OutputAsync(["inspect", .. args]));
        return document.RootElement[0].Clone();
    }

    /// <summary>The IDs <c>docker ... ls -q</c> lists for a filter.</summary>
    public static async Task<IReadOnlyList<string>> ListAsync(string kind, params string[] filters)
    {
        var all = kind == "container" ? new[] { "-a" } : [];
        var output = await OutputAsync([kind, "ls", "-q", .. all, .. filters.SelectMany(f => new[] { "--filter", f })]);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
