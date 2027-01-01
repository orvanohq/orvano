using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// The end of a process that could not start: one exit code for every cause. Left unhandled, the exception would abort
/// the runtime with SIGABRT, which the kernel never delivers to a container's PID 1 that has no handler for it: the
/// process would spin at full CPU instead of exiting, and the container would never be restarted.
/// </summary>
public static class StartupFailure
{
    /// <summary>The exit code of a process that could not start.</summary>
    public const int ExitCode = 1;

    /// <summary>
    /// Says on stderr why the process could not start, for a failure before the host runs and logs its own. A refused
    /// setting is told by its message alone, which names the setting; anything else keeps its stack trace.
    /// </summary>
    public static async Task<int> ReportAsync(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        await Console.Error.WriteLineAsync(exception is OptionsValidationException ? exception.Message : exception.ToString()).ConfigureAwait(false);
        return ExitCode;
    }
}
