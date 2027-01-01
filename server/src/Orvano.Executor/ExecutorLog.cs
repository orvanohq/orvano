namespace Orvano.Executor;

/// <summary>Every executor log line (spec 0053, AC-14): project IDs, container names, outcomes and reasons, never an
/// env value, the token, a body, a header value, build source or a build log line.</summary>
internal static partial class ExecutorLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Egress proxy listening on port {Port}")]
    public static partial void EgressListening(this ILogger logger, int port);

    [LoggerMessage(Level = LogLevel.Error, Message = "Egress could not accept a connection ({Error}); it tries again in {Milliseconds} ms")]
    public static partial void EgressAcceptFailed(this ILogger logger, string error, double milliseconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Egress refused a connection from {Remote} on {Local}: not a registered sandbox container")]
    public static partial void EgressUnregistered(this ILogger logger, string remote, string local);

    [LoggerMessage(Level = LogLevel.Information, Message = "Egress allowed for project {ProjectId}: {Host}:{Port}")]
    public static partial void EgressAllowed(this ILogger logger, string projectId, string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Egress API route for project {ProjectId}")]
    public static partial void EgressApiRoute(this ILogger logger, string projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The log stream of run container {Container} ended while it runs; following again ({Reason})")]
    public static partial void RunLogRestarted(this ILogger logger, string container, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Egress refused a malformed request from project {ProjectId}")]
    public static partial void EgressMalformed(this ILogger logger, string projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Egress denied for project {ProjectId}: {Host}:{Port} ({Reason})")]
    public static partial void EgressDenied(this ILogger logger, string projectId, string host, int port, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Docker is not reachable through the socket proxy: {Reason}")]
    public static partial void DockerUnreachable(this ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Build {Container} of project {ProjectId} could not start: {Reason}")]
    public static partial void BuildStartFailed(this ILogger logger, string container, string projectId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Build {Container} of project {ProjectId} cancelled by the caller")]
    public static partial void BuildCancelled(this ILogger logger, string container, string projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Build {Container} could not be killed, trying again: {Reason}")]
    public static partial void BuildKillFailed(this ILogger logger, string container, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Build {BuildId} of project {ProjectId}: {Result} in {DurationMs} ms")]
    public static partial void BuildFinished(this ILogger logger, string buildId, string projectId, string result, long durationMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The log stream of build {Container} ended early: {Reason}")]
    public static partial void BuildLogEnded(this ILogger logger, string container, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the sandbox network of project {ProjectId}")]
    public static partial void NetworkRemoved(this ILogger logger, string projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subnet {Subnet} was taken while creating a sandbox network; trying the next")]
    public static partial void SubnetTaken(this ILogger logger, System.Net.IPNetwork subnet);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the sandbox network of project {ProjectId} on {Subnet}")]
    public static partial void NetworkCreated(this ILogger logger, string projectId, System.Net.IPNetwork subnet);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted function image {BuildId} of project {ProjectId}")]
    public static partial void ImageDeleted(this ILogger logger, string buildId, string projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed every sandbox object of project {ProjectId}")]
    public static partial void ProjectForgotten(this ILogger logger, string projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not remove sandbox container {Container}: {Reason}")]
    public static partial void RemoveFailed(this ILogger logger, string container, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup cleanup removed {Count} sandbox containers and networks of instance {Instance}")]
    public static partial void CleanupDone(this ILogger logger, int count, string instance);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup cleanup failed, trying again: {Reason}")]
    public static partial void CleanupRetry(this ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invocation of project {ProjectId} cancelled by the caller; removed {Container}")]
    public static partial void InvocationCancelled(this ILogger logger, string projectId, string container);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Docker refused to start a sandbox container for project {ProjectId}: {Reason}")]
    public static partial void RunStartRefused(this ILogger logger, string projectId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invocation of project {ProjectId} in {Container}: {Outcome} in {DurationMs} ms, cold start {ColdStart}")]
    public static partial void InvocationFinished(this ILogger logger, string projectId, string container, string outcome, long durationMs, bool coldStart);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sandbox reaper failed and runs again at the next interval: {Reason}")]
    public static partial void ReaperFailed(this ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Docker's storage driver cannot hold a build to its disk cap: Builds:DiskQuota auto runs builds with the watch and the file size limit alone, required refuses them")]
    public static partial void DiskQuotaUnavailable(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not pull the build base image {Reference}: {Reason}")]
    public static partial void BaseImagePullFailed(this ILogger logger, string reference, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Site request of project {ProjectId} in {Container}: {Outcome} in {DurationMs} ms, cold start {ColdStart}")]
    public static partial void SiteRequestFinished(this ILogger logger, string projectId, string container, string outcome, long durationMs, bool coldStart);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A site instance of project {ProjectId} could not start: {Reason}")]
    public static partial void SiteStartFailed(this ILogger logger, string projectId, string reason);
}
