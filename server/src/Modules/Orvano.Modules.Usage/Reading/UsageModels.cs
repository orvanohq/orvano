using Orvano.Wire.Ids;

namespace Orvano.Modules.Usage.Reading;

/// <summary>
/// The answer of <c>project_usage.get</c> (spec 0084, AC-6): a project's counts for a window, hour by hour, its measured
/// users and storage, and its health. Counts still in a server's memory (at most one flush interval) are not in it.
/// </summary>
/// <param name="Window"><c>24h</c> or <c>7d</c>.</param>
/// <param name="Since">The start of the window's first hour bucket.</param>
/// <param name="Until">The server's time when it answered.</param>
/// <param name="Requests">Requests to the project's client and server endpoints and its functions in the window.</param>
/// <param name="Errors">Those of them answered with a status of 500 or more.</param>
/// <param name="FunctionRuns">Function runs recorded in the window.</param>
/// <param name="FunctionFailures">Those of them whose outcome is not <c>ok</c>.</param>
/// <param name="Hours">Every hour bucket of the window, oldest first, zeros included: 24 or 168 of them.</param>
/// <param name="Users">The project's users, or null before the first measure.</param>
/// <param name="Storage">The bytes and files in the project's buckets, or null before the first measure.</param>
/// <param name="Health">The project's health, computed now.</param>
/// <param name="MeasuredAt">When users, storage, webhooks and domains were last measured, or null.</param>
internal sealed record ProjectUsage(
    string Window,
    DateTimeOffset Since,
    DateTimeOffset Until,
    long Requests,
    long Errors,
    long FunctionRuns,
    long FunctionFailures,
    IReadOnlyList<UsageHour> Hours,
    UsageUsers? Users,
    UsageStorage? Storage,
    ProjectHealth Health,
    DateTimeOffset? MeasuredAt);

/// <summary>One UTC hour bucket of a project's counts.</summary>
/// <param name="At">The start of the hour.</param>
/// <param name="Requests">Requests in the hour.</param>
/// <param name="Errors">Requests answered with 500 or more.</param>
/// <param name="FunctionRuns">Function runs recorded.</param>
/// <param name="FunctionFailures">Function runs whose outcome is not <c>ok</c>.</param>
internal sealed record UsageHour(DateTimeOffset At, long Requests, long Errors, long FunctionRuns, long FunctionFailures);

/// <summary>A project's end users, as of the last measure.</summary>
/// <param name="Total">Every user.</param>
/// <param name="Active">Users who signed in during the window, counted at the last measure.</param>
internal sealed record UsageUsers(long Total, long Active);

/// <summary>What a project stores in its buckets, as of the last measure.</summary>
/// <param name="Bytes">The total size of its files.</param>
/// <param name="Files">The number of files.</param>
internal sealed record UsageStorage(long Bytes, long Files);

/// <summary>A project's health (spec 0084, AC-8): <c>healthy</c> with no issues, else <c>attention</c> and each issue.</summary>
/// <param name="Status"><c>healthy</c> or <c>attention</c>.</param>
/// <param name="Issues">The issues, in the order <c>failing_webhooks</c>, <c>failing_domains</c>, <c>error_rate</c>.</param>
internal sealed record ProjectHealth(string Status, IReadOnlyList<HealthIssue> Issues);

/// <summary>One health issue.</summary>
/// <param name="Kind"><c>failing_webhooks</c>, <c>failing_domains</c> or <c>error_rate</c>.</param>
/// <param name="Count">The failing webhooks or domains, or the errors of the last two hour buckets for <c>error_rate</c>.</param>
/// <param name="Requests">The requests of the last two hour buckets, for <c>error_rate</c> only; null otherwise.</param>
internal sealed record HealthIssue(string Kind, long Count, long? Requests);

/// <summary>One project's usage in short, for the Projects page (spec 0084, AC-7).</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Requests">Requests in the last 24 hours.</param>
/// <param name="Errors">Errors in the last 24 hours.</param>
/// <param name="UsersTotal">Its users, or null before the first measure.</param>
/// <param name="StorageBytes">The bytes in its buckets, or null before the first measure.</param>
/// <param name="Health">Its health, computed now.</param>
/// <param name="MeasuredAt">When it was last measured, or null.</param>
internal sealed record ProjectUsageSummary(ProjectId ProjectId, long Requests, long Errors, long? UsersTotal, long? StorageBytes, ProjectHealth Health,
    DateTimeOffset? MeasuredAt);

/// <summary>The answer of <c>project_usage.list</c>: one item per listed project that exists, in the order asked.</summary>
/// <param name="Data">The projects' usage.</param>
internal sealed record ProjectUsageList(IReadOnlyList<ProjectUsageSummary> Data);
