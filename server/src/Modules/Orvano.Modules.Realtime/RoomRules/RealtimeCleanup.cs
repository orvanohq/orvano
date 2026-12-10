using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Realtime.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.RoomRules;

internal sealed record RealtimeProjectRef(ProjectId ProjectId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RealtimeProjectRef))]
internal sealed partial class RealtimeJsonContext : JsonSerializerContext;

internal static class RealtimeJobs
{
    public static readonly JobDefinition<RealtimeProjectRef> ForgetProject =
        new("realtime.forget_project", RealtimeJsonContext.Default.RealtimeProjectRef, new JobOptions());
}

/// <summary>
/// On <c>project.deleted</c>, queues <c>realtime.forget_project</c> (spec 0044, "Data model"). The module's only
/// bookmark; the dispatcher still holds none.
/// </summary>
internal sealed class RealtimeProjectsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "realtime_projects";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [ProjectDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != ProjectDeleted.Type)
            {
                continue;
            }

            var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.ProjectDeleted)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no project.deleted payload.");
            await queue.EnqueueAsync(context.Connection, context.Transaction, RealtimeJobs.ForgetProject, new RealtimeProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"realtime.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Deletes a deleted project's room rules in one statement, with no event, as every module does (spec 0044).</summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, ILogger<ForgetProjectJob> logger) : IJobHandler<RealtimeProjectRef>
{
    public async Task HandleAsync(JobContext<RealtimeProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await RoomRuleStore.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        int rules;
        await using (var delete = new NpgsqlCommand("DELETE FROM realtime.room_rules WHERE project_id = $1", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            rules = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogForgot(logger, projectId, rules);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot project {ProjectId}: {Rules} room rules")]
    private static partial void LogForgot(ILogger logger, ProjectId projectId, int rules);
}
