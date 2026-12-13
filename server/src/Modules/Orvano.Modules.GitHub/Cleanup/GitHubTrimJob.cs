using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.GitHub.Client;
using Orvano.Modules.GitHub.Persistence;

namespace Orvano.Modules.GitHub.Cleanup;

/// <summary>The module's jobs.</summary>
internal static class GitHubJobs
{
    /// <summary>The daily trim's cron line (spec 0066, AC-17).</summary>
    public const string TrimCron = "25 3 * * *";

    /// <summary><c>github.trim</c>: deletes old delivery IDs and expired manifest flows.</summary>
    public static readonly JobDefinition<NoPayload> Trim =
        new("github.trim", GitHubJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>
/// <c>github.trim</c> (spec 0066, AC-17): daily, deletes <c>github.deliveries</c> rows older than
/// <c>GitHub:DeliveryRetention</c> and expired <c>github.manifest_flows</c> rows. No event (a named exception, AC-13).
/// </summary>
internal sealed partial class GitHubTrimJob(NpgsqlDataSource database, IOptions<GitHubOptions> options, TimeProvider time, ILogger<GitHubTrimJob> logger)
    : IJobHandler<NoPayload>
{
    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var deliveries = database.CreateCommand("DELETE FROM github.deliveries WHERE received_at < $1");
        deliveries.Parameters.Add(GitHubSql.Time(now - options.Value.DeliveryRetention));
        var trimmed = await deliveries.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await using var flows = database.CreateCommand("DELETE FROM github.manifest_flows WHERE expires_at <= $1");
        flows.Parameters.Add(GitHubSql.Time(now));
        var expired = await flows.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        LogTrimmed(logger, trimmed, expired);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Deliveries} GitHub delivery IDs and {Flows} expired manifest flows")]
    private static partial void LogTrimmed(ILogger logger, int deliveries, int flows);
}
