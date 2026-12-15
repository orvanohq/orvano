using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Files;
using Orvano.Modules.Storage.Persistence;
using Orvano.Modules.Storage.Transforms;
using Orvano.Modules.Storage.Uploads;
using Orvano.Wire.Api;
using Orvano.Wire.Events;

namespace Orvano.Modules.Storage;

/// <summary>The Storage module's two public entry points (spec 0041).</summary>
public static class StorageModule
{
    /// <summary>
    /// Registers the module: the <c>Storage</c> settings (checked at startup), its DbContext on the <c>storage</c>
    /// schema, the blob store <c>Storage:Backend</c> picks (local disk or S3, spec 0047) and its startup checks, the bucket and file events and errors, the
    /// <c>storage_projects</c> consumer, the blob delete and forget jobs, the daily sweep, the <c>Orvano.Storage</c>
    /// meter and <see cref="IBucketReadRules"/> for realtime (spec 0042). Call it after <c>AddProjectsModule</c>, whose directory it reads.
    /// </summary>
    public static IServiceCollection AddStorageModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<StorageOptions>().BindConfiguration(StorageOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<StorageOptions>, StorageOptionsValidator>();
        services.AddSingleton<IBackedUpRoot, Backups.StorageBackedUpRoot>();
        services.AddSingleton<IStoreIdentity, Backups.StoreIdentity>();
        services.AddScoped<StoreCheck>();
        services.AddScoped<IStoreCheck, Backups.RestoreStoreCheck>();
        services.AddOrvanoDbContext<StorageDbContext>(
            StorageDbContext.Schema,
            startupTask: (provider, cancellationToken) => provider.GetRequiredService<StoreCheck>().RunAsync(cancellationToken),
            functions: [StorageDbContext.RecentBlobs],
            appendOnlyTables: [StorageDbContext.StoreIdentityTable]);
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<StorageMetrics>();
        services.AddSingleton<LocalBlobStore>();
        services.AddSingleton<S3Client>();
        services.AddSingleton<S3BlobStore>();
        services.AddSingleton<IBlobStore>(provider => provider.GetRequiredService<IOptions<StorageOptions>>().Value.UsesS3
            ? provider.GetRequiredService<S3BlobStore>()
            : provider.GetRequiredService<LocalBlobStore>());
        services.AddHostedService<StorageRootCheck>();
        services.AddSingleton<TransformCache>();
        services.AddSingleton<TransformGate>();
        services.AddSingleton<ImageTransforms>();
        services.AddHostedService<TransformCacheStartup>();
        services.AddScoped<FileEndpoints.Changes>();
        services.AddSingleton<IBucketReadRules, Access.BucketReadRules>();
        services.AddSingleton<IStorageTotals, Files.StorageTotalsReader>();
        services.AddScoped<IFileReferences, References.FileReferences>();
        services.AddScoped<Buckets.BucketDeletion>();
        services.AddScoped<IApprovalTarget, Buckets.BucketDeleteApprovalTarget>();
        services.AddEvents(
            BucketCreated.Definition, BucketUpdated.Definition, BucketDeleted.Definition,
            StoredFileCreated.Definition, StoredFileUpdated.Definition, StoredFileDeleted.Definition);
        services.AddErrors([.. StorageErrors.All]);
        services.AddEventConsumer<StorageProjectsConsumer>();
        services.AddJob<DeleteBlobs, DeleteBlobsJob>(StorageJobs.DeleteBlobs);
        services.AddJob<StorageProjectRef, ForgetProjectJob>(StorageJobs.ForgetProject);
        services.AddJob<NoPayload, SweepJob>(StorageJobs.Sweep);
        services.AddJob<References.DeleteRowFiles, References.DeleteRowFilesJob>(References.DeleteRowFilesJob.Definition);
        services.AddSchedule(StorageJobs.Sweep.Kind, StorageJobs.SweepCron, StorageJobs.Sweep, NoPayload.Value);
        services.AddJob<NoPayload, UploadTrimJob>(UploadTrimJob.Definition);
        services.AddSchedule(UploadTrimJob.Definition.Kind, UploadTrimJob.Cron, UploadTrimJob.Definition, NoPayload.Value);
        return services;
    }

    /// <summary>
    /// Maps <c>/v1/storage/buckets</c> with its file and resumable upload twins (tagged <c>management</c>) and the
    /// <c>client</c> file and upload endpoints under <c>/v1/storage/{bucket}/files</c> and <c>/v1/storage/{bucket}/uploads</c>
    /// (spec 0045), each in the project the <c>Orvano-Project</c> header (or the key) names.
    /// </summary>
    public static RouteGroupBuilder MapStorageEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        var settings = ((IEndpointRouteBuilder)v1).ServiceProvider.GetRequiredService<IOptions<StorageOptions>>().Value;
        var maxUploadBody = settings.MaxUploadSize + UploadReader.Overhead;
        var buckets = v1.MapGroup("/storage/buckets").WithSurface(ApiSurface.Management).RequiresProject();
        BucketEndpoints.Map(buckets);
        FileEndpoints.MapManagement(buckets, maxUploadBody);
        FileBrowse.Map(buckets);
        FileEndpoints.MapClient(v1, maxUploadBody);
        FileEndpoints.MapServe(v1);

        // Spec 0045: an append streams at most the bytes still missing, which the handler caps; Kestrel's own limit sits
        // one byte above the largest file so the handler sees the overflow itself.
        var maxChunkBody = settings.MaxFileSize + 1;
        UploadEndpoints.MapManagement(buckets, maxChunkBody);
        UploadEndpoints.MapClient(v1, maxChunkBody);
        return v1;
    }
}
