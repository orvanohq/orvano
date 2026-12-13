using Npgsql;
using Orvano.Infrastructure.Scheduling;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Triggers;

/// <summary>
/// A cron trigger's one data schedule in <c>core.schedules</c> (spec 0064, AC-9), written through <see cref="IScheduler"/> in the
/// caller's open transaction, so it commits or rolls back with the trigger change.
/// </summary>
internal static class TriggerSchedules
{
    /// <summary>The schedule's name: <c>functions.trigger:&lt;trigger uuid&gt;</c>.</summary>
    public static string Name(TriggerId triggerId) => $"functions.trigger:{triggerId.Value:D}";

    /// <summary>Creates or changes the schedule of a cron trigger, with its line, zone, on and off state, organization and project.</summary>
    public static Task UpsertAsync(IScheduler scheduler, NpgsqlConnection connection, NpgsqlTransaction transaction, TriggerRow trigger,
        OrganizationId? organizationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(trigger);
        if (!trigger.IsCron)
        {
            throw new ArgumentException("Only a cron trigger has a schedule.", nameof(trigger));
        }

        return scheduler.UpsertAsync(connection, transaction,
            new ScheduleRequest<FireCron>(Name(trigger.Id), trigger.Cron!, FunctionsJobs.FireCron, new FireCron(trigger.Id))
            {
                TimeZone = trigger.TimeZone!,
                OrganizationId = organizationId,
                ProjectId = trigger.ProjectId,
                Enabled = trigger.Enabled,
            },
            cancellationToken);
    }

    /// <summary>Deletes each trigger's schedule; a trigger with none is skipped.</summary>
    public static async Task DeleteAsync(IScheduler scheduler, NpgsqlConnection connection, NpgsqlTransaction transaction, IEnumerable<TriggerId> triggers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(triggers);
        foreach (var trigger in triggers)
        {
            await scheduler.DeleteAsync(connection, transaction, Name(trigger), cancellationToken).ConfigureAwait(false);
        }
    }
}
