using System.Text.Json.Serialization;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Backups.Engine;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Jobs;

/// <summary>The payload of <c>backups.run</c>: a requested run's row, or (with no ID) the nightly backup.</summary>
/// <param name="BackupId">The queued run, or null for the nightly.</param>
internal sealed record RunBackup(BackupId? BackupId);

/// <summary>The payload of the jobs that work for one project.</summary>
/// <param name="ProjectId">The project.</param>
internal sealed record BackupProjectRef(ProjectId ProjectId);

/// <summary>The payload of <c>backups.restore_project</c>.</summary>
/// <param name="RestoreId">The queued restore.</param>
internal sealed record RestoreProject(RestoreId RestoreId);

/// <summary>The JSON metadata of the module's job payloads and its manifest.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RunBackup))]
[JsonSerializable(typeof(BackupProjectRef))]
[JsonSerializable(typeof(RestoreProject))]
[JsonSerializable(typeof(NoPayload))]
[JsonSerializable(typeof(BackupManifest))]
[JsonSerializable(typeof(Restore.RestoreMarker))]
internal sealed partial class BackupsJsonContext : JsonSerializerContext;

/// <summary>The module's job kinds (spec 0092).</summary>
internal static class BackupJobs
{
    /// <summary>The schedule's name: <c>backups.nightly</c>.</summary>
    public const string NightlySchedule = "backups.nightly";

    /// <summary>Hourly at half past.</summary>
    public const string TrimCron = "30 * * * *";

    // A run waits for the run lock a minute at a time, for up to about a day; the run itself stops at Backups:Timeout.
    private static readonly JobOptions LongRun = new() { MaxAttempts = 100, Timeout = TimeSpan.FromHours(25), FirstRetryDelay = TimeSpan.FromMinutes(15), BackoffFactor = 1, MaxRetryDelay = TimeSpan.FromMinutes(15) };

    /// <summary><c>backups.run</c>: run a requested backup, or the nightly one.</summary>
    public static readonly JobDefinition<RunBackup> Run = new("backups.run", BackupsJsonContext.Default.RunBackup, LongRun);

    /// <summary><c>backups.restore_project</c>: restore one project's rows from a backup.</summary>
    public static readonly JobDefinition<RestoreProject> RestoreProject = new("backups.restore_project", BackupsJsonContext.Default.RestoreProject, LongRun);

    /// <summary><c>backups.trim</c>: the retention.</summary>
    public static readonly JobDefinition<NoPayload> Trim = new("backups.trim", BackupsJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1, Timeout = TimeSpan.FromMinutes(30) });

    /// <summary><c>backups.forget_project</c>: delete a deleted project's own backups.</summary>
    public static readonly JobDefinition<BackupProjectRef> ForgetProject = new("backups.forget_project", BackupsJsonContext.Default.BackupProjectRef, new JobOptions { Timeout = TimeSpan.FromMinutes(30) });
}
