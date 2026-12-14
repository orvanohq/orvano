using Orvano.Contracts;

namespace Orvano.Modules.Functions.Runs;

/// <summary>
/// Counts a stored run for the project's usage figures (spec 0084, AC-2): one run, and one failure when its outcome is not
/// <c>ok</c> (a refusal included). Called only after the run's row is committed.
/// </summary>
internal static class RunUsage
{
    public static void Count(IUsageCounter usage, RunToRecord run, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(run);
        usage.FunctionRun(run.ProjectId, !string.Equals(run.Outcome, "ok", StringComparison.Ordinal), at);
    }
}
