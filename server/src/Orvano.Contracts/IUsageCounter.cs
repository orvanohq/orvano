using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Counts a project's app traffic for its usage figures (spec 0084, AC-1 to AC-3). Each call adds to an in memory table
/// keyed by project and UTC hour and returns at once: it never waits, throws or opens a connection. The Usage module writes
/// the counts once a minute; without it the count goes nowhere.
/// </summary>
public interface IUsageCounter
{
    /// <summary>Counts one request of <paramref name="projectId"/> answered with <paramref name="status"/> at <paramref name="at"/>; 500 and up is an error.</summary>
    void Request(ProjectId projectId, int status, DateTimeOffset at);

    /// <summary>Counts one recorded function run of <paramref name="projectId"/> at <paramref name="at"/>; <paramref name="failed"/> when its outcome is not <c>ok</c>.</summary>
    void FunctionRun(ProjectId projectId, bool failed, DateTimeOffset at);
}
