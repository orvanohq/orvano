using System.Diagnostics;
using System.Reflection;

namespace Orvano.IntegrationTests;

/// <summary>Runs the built <c>Orvano.Host.dll</c> as its own process, the way the container's entrypoint does.</summary>
internal static class BuiltHost
{
    /// <summary>
    /// Runs the host with <paramref name="args"/> and no connection string or <c>Secrets</c> settings from this process,
    /// then <paramref name="environment"/> on top (a null value removes the variable). Kills it and fails the test when it
    /// has not exited within <paramref name="deadline"/>.
    /// </summary>
    public static async Task<(int Code, string Output, string Errors)> RunAsync(
        string[] args, IReadOnlyDictionary<string, string?> environment, TimeSpan deadline, CancellationToken cancel)
    {
        var configuration = typeof(BuiltHost).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var dll = Path.Combine(ContractCases.RepoRoot, "server", "src", "Orvano.Host", "bin", configuration, "net10.0", "Orvano.Host.dll");
        Assert.True(File.Exists(dll), $"Build the host first: {dll} is missing.");

        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = ContractCases.RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(dll);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var key in start.Environment.Keys
                     .Where(k => k.StartsWith("ConnectionStrings", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Secrets", StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            start.Environment.Remove(key);
        }

        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(cancel);
        var errors = process.StandardError.ReadToEndAsync(cancel);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(deadline);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(cancel);
            Assert.Fail($"The host did not exit within {deadline}. Its errors:\n{await errors}");
        }

        return (process.ExitCode, await output, await errors);
    }
}
