using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Setup;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Jobs;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire.Api;
using Orvano.Wire.Events;

namespace Orvano.Modules.Backups;

/// <summary>The Backups module's two public entry points (spec 0092).</summary>
public static class BackupsModule
{
    /// <summary>
    /// Registers the module: the <c>Backups</c> settings (checked at startup), its context on the <c>backups</c> schema
    /// (full rights on its three tables), the target, the runner, the jobs and the nightly schedule (only while
    /// <c>Backups:Enabled</c> is true), the events and errors, and the startup check of the work folder.
    /// </summary>
    public static IServiceCollection AddBackupsModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<BackupsOptions>().BindConfiguration(BackupsOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<BackupsOptions>, BackupsOptionsValidator>();
        services.AddOrvanoDbContext<BackupsDbContext>(BackupsDbContext.Schema,
            startupTask: (provider, cancellationToken) => BackupsStartup.RunAsync(provider.GetRequiredService<IOptions<BackupsOptions>>().Value, cancellationToken));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IBackupTarget>(provider =>
        {
            var settings = provider.GetRequiredService<IOptions<BackupsOptions>>();
            return settings.Value.UsesS3 ? new S3Target(settings) : new LocalTarget(settings.Value.LocalPath);
        });
        services.AddScoped<BackupRunner>();
        services.AddSingleton<Restore.BackupVerifier>();
        services.AddScoped<Restore.InstanceRestore>();
        services.AddJob<RunBackup, RunBackupJob>(BackupJobs.Run);
        services.AddScoped<BackupExpiry>();
        services.AddJob<NoPayload, TrimBackupsJob>(BackupJobs.Trim);
        services.AddSchedule(BackupJobs.Trim.Kind, BackupJobs.TrimCron, BackupJobs.Trim, NoPayload.Value);
        services.AddJob<BackupProjectRef, ForgetProjectBackupsJob>(BackupJobs.ForgetProject);
        services.AddJob<RestoreProject, RestoreProjectJob>(BackupJobs.RestoreProject);
        services.AddEventConsumer<BackupsProjectsConsumer>();

        // The schedule is code (spec 0007); with backups off it is never registered, so the nightly enqueues nothing.
        var settings = new BackupsOptions();
        configuration.GetSection(BackupsOptions.Section).Bind(settings);
        if (settings.Enabled && Infrastructure.Scheduling.CronSchedule.TryParse(settings.Schedule, settings.TimeZone, out _, out _))
        {
            services.AddSchedule(BackupJobs.NightlySchedule, settings.Schedule, BackupJobs.Run, new RunBackup(null), settings.TimeZone);
        }

        services.AddEvents(
            BackupChanged.Requested,
            BackupChanged.Started,
            BackupSucceeded.Definition,
            BackupFailed.Definition,
            BackupChanged.Expired,
            DbRestoreChanged.Requested,
            DbRestoreChanged.Started,
            DbRestoreSucceeded.Definition,
            DbRestoreFailed.Definition,
            InstanceRestored.Definition,
            InstanceUpgraded.Definition);
        services.AddErrors([.. BackupsErrors.All]);
        services.AddSetupCheck<Setup.BackupSetupCheck>();
        return services;
    }

    /// <summary>Maps the instance backup endpoints under <c>/v1/backups</c> and the project ones under <c>/v1/db</c>, tagged <c>management</c>.</summary>
    public static RouteGroupBuilder MapBackupsEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        Endpoints.BackupEndpoints.Map(v1.MapGroup("/backups").WithSurface(ApiSurface.Management));
        Endpoints.DbBackupEndpoints.Map(v1.MapGroup("/db").WithSurface(ApiSurface.Management).RequiresProject());
        return v1;
    }
}

/// <summary>The module's startup task (spec 0092, AC-4): makes the folders a backup writes in and proves they can be written.</summary>
internal static class BackupsStartup
{
    public static Task RunAsync(BackupsOptions options, CancellationToken cancellationToken)
    {
        if (!CanWrite(options))
        {
            throw new DatabaseStartupException(
                $"Orvano cannot write its backup folder {options.LocalPath}. Make {options.Folder} writable by the orvano user (uid 1654): sudo chown 1654:1654 {options.Folder}");
        }

        return Task.CompletedTask;
    }

    /// <summary>Whether the work folder can be written and, for the local target, the folder each backup makes its own in.</summary>
    public static bool CanWrite(BackupsOptions options) => LocalTarget.CanWrite(options.WorkPath) && (options.UsesS3 || LocalTarget.CanWrite(options.LocalPath));
}
