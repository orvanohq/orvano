using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Orvano.Cli.Core;

/// <summary>One program to run: its name, its arguments (never a shell line) and where its output goes.</summary>
/// <param name="File">The program, looked up on <c>PATH</c>, such as <c>docker</c>.</param>
/// <param name="Arguments">Each argument as is; nothing is split or expanded.</param>
/// <param name="ErrorTo">When set, each line the program writes to stderr goes here as it comes, instead of into the result.</param>
/// <param name="OutputTo">When set, each line the program writes to stdout goes here as it comes, instead of into the result.</param>
/// <param name="KeepVariable">
/// When set, the child gets the CLI's environment with only the variables this answers true for (spec 0059, AC-2a);
/// when null it gets the whole environment.
/// </param>
internal sealed record ProcessRun(
    string File,
    IReadOnlyList<string> Arguments,
    TextWriter? ErrorTo = null,
    TextWriter? OutputTo = null,
    Func<string, bool>? KeepVariable = null)
{
    public override string ToString() => $"{File} {string.Join(' ', Arguments)}";
}

/// <summary>How a program ended, and what it wrote that was not passed through.</summary>
/// <param name="ExitCode">Its exit code; <c>-1</c> when it could not be started.</param>
/// <param name="Output">What it wrote to stdout, unless that was passed through.</param>
/// <param name="Error">What it wrote to stderr, unless that was passed through.</param>
/// <param name="Started">Whether it started at all (false: not installed or not on <c>PATH</c>).</param>
internal sealed record ProcessResult(int ExitCode, string Output, string Error, bool Started = true)
{
    public bool Succeeded => Started && ExitCode == 0;
}

/// <summary>The real <see cref="CliHost.RunProcess"/> and <see cref="CliHost.IsPortFree"/>.</summary>
internal static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(ProcessRun run, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(run.File)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in run.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (run.KeepVariable is { } keep)
        {
            foreach (var name in start.Environment.Keys.Where(name => !keep(name)).ToList())
            {
                start.Environment.Remove(name);
            }
        }

        using var process = new Process { StartInfo = start };
        var output = new StringBuilder();
        var error = new StringBuilder();
        var outputDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A line that cannot be passed on (a full disk, say) stops the program: nobody would see what it does next. It is
        // thrown from here, not from the reader's own thread, where it would end the process.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Exception? broken = null;
        void Pass(string? line, TextWriter? to, StringBuilder buffer, TaskCompletionSource done)
        {
            try
            {
                Take(line, Volatile.Read(ref broken) is null ? to : TextWriter.Null, buffer, done);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                Interlocked.CompareExchange(ref broken, e, null);
                stop.Cancel();
            }
        }

        process.OutputDataReceived += (_, e) => Pass(e.Data, run.OutputTo, output, outputDone);
        process.ErrorDataReceived += (_, e) => Pass(e.Data, run.ErrorTo, error, errorDone);
        try
        {
            if (!process.Start())
            {
                return new ProcessResult(-1, "", "", Started: false);
            }
        }
        catch (Win32Exception e)
        {
            return new ProcessResult(-1, "", e.Message, Started: false);
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            if (broken is not null)
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                ExceptionDispatchInfo.Throw(broken);
            }

            throw;
        }

        await Task.WhenAll(outputDone.Task, errorDone.Task).ConfigureAwait(false);
        if (broken is not null)
        {
            ExceptionDispatchInfo.Throw(broken);
        }

        return new ProcessResult(process.ExitCode, output.ToString(), error.ToString());
    }

    private static void Take(string? line, TextWriter? to, StringBuilder buffer, TaskCompletionSource done)
    {
        if (line is null)
        {
            done.TrySetResult();
            return;
        }

        if (to is null)
        {
            lock (buffer)
            {
                buffer.Append(line).Append('\n');
            }

            return;
        }

        lock (to)
        {
            to.WriteLine(line);
            to.Flush();
        }
    }

    public static bool IsPortFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
