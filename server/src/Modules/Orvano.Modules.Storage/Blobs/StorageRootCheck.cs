using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orvano.Modules.Storage.Blobs;

/// <summary>
/// The startup check of spec 0041 (AC-19): creates <c>Storage:RootPath</c> with its <c>projects</c> and <c>tmp</c>
/// folders (mode 700 on Unix), writes and deletes a probe file, and stops the host naming the path when it cannot.
/// </summary>
internal sealed partial class StorageRootCheck(IOptions<StorageOptions> options, ILogger<StorageRootCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(options.Value.RootPath);
        try
        {
            LocalBlobStore.CreateFolder(root);
            LocalBlobStore.CreateFolder(Path.Combine(root, LocalBlobStore.ProjectsFolder));
            LocalBlobStore.CreateFolder(Path.Combine(root, LocalBlobStore.TempFolder));
            var probe = Path.Combine(root, LocalBlobStore.TempFolder, $"probe-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, [1]);
            File.Delete(probe);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LogUnwritable(logger, root, exception);
            throw new InvalidOperationException(
                $"The storage folder {root} (the setting Storage:RootPath) cannot be created or written: {exception.Message}", exception);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Critical, Message = "The storage folder {Root} (Storage:RootPath) cannot be created or written")]
    private static partial void LogUnwritable(ILogger logger, string root, Exception exception);
}
