using Orvano.Modules.Backups.Engine;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Targets;

/// <summary>
/// The local target (spec 0092, AC-4): <c>&lt;root&gt;/&lt;bkp_id&gt;/</c>, the folder <c>0700</c> and its files
/// <c>0600</c>, each written as <c>&lt;name&gt;.part</c> and renamed. <c>tmp/</c> under the root is the work folder, never
/// a backup. The root is <c>Backups:LocalPath</c>, or a read only <c>--source</c> folder for the restore commands.
/// </summary>
internal sealed class LocalTarget(string root) : IBackupTarget
{
    private const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public string Name => BackupsOptions.LocalTarget;

    public string Root { get; } = root;

    public Task<IBackupWriter> BeginAsync(BackupId id, CancellationToken cancellationToken)
    {
        var folder = Folder(id);
        try
        {
            Directory.CreateDirectory(Root);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            CreateFolder(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Translate(exception, "The backup folder could not be created.");
        }

        return Task.FromResult<IBackupWriter>(new Writer(this, folder));
    }

    public async Task<byte[]?> ReadManifestAsync(BackupId id, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Folder(id), BackupManifest.FileName);
        try
        {
            return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Translate(exception, "A backup manifest could not be read.");
        }
    }

    public Task<Stream> OpenReadAsync(BackupId id, string fileName, CancellationToken cancellationToken)
    {
        try
        {
            return Task.FromResult<Stream>(new FileStream(Path.Combine(Folder(id), CheckedName(fileName)), new FileStreamOptions
            {
                Mode = System.IO.FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                BufferSize = 1024 * 1024,
            }));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Translate(exception, "A backup file could not be opened.");
        }
    }

    public Task<IReadOnlyList<(BackupId Id, DateTimeOffset LastWrite, bool Complete)>> ListAsync(CancellationToken cancellationToken)
    {
        var list = new List<(BackupId, DateTimeOffset, bool)>();
        try
        {
            if (Directory.Exists(Root))
            {
                foreach (var folder in new DirectoryInfo(Root).EnumerateDirectories())
                {
                    if (BackupId.TryParse(folder.Name, null, out var id) && id.ToString() == folder.Name)
                    {
                        list.Add((id, new DateTimeOffset(folder.LastWriteTimeUtc, TimeSpan.Zero), File.Exists(Path.Combine(folder.FullName, BackupManifest.FileName))));
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Translate(exception, "The backup folder could not be listed.");
        }

        return Task.FromResult<IReadOnlyList<(BackupId, DateTimeOffset, bool)>>(list);
    }

    public Task DeleteAsync(BackupId id, CancellationToken cancellationToken)
    {
        var folder = Folder(id);
        try
        {
            var manifest = Path.Combine(folder, BackupManifest.FileName);
            if (File.Exists(manifest))
            {
                File.Delete(manifest);
            }

            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Already gone.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Translate(exception, "A backup could not be deleted.");
        }

        return Task.CompletedTask;
    }

    public Task CleanLeftoversAsync(DateTimeOffset before, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Writes and deletes a probe file in <paramref name="folder"/>; answers whether it could.</summary>
    public static bool CanWrite(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, $".probe-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, [1]);
            File.Delete(probe);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static BackupTargetException Translate(Exception exception, string message) => exception switch
    {
        UnauthorizedAccessException => new BackupTargetException(FailureReasonsLocal.Unwritable, message, exception),
        IOException io when IsOutOfSpace(io) => new BackupTargetException(FailureReasonsLocal.OutOfSpace, message, exception),
        _ => new BackupTargetException(FailureReasonsLocal.Unavailable, message, exception),
    };

    /// <summary>Whether an I/O error is a full disk (ENOSPC 28 or EDQUOT 122 on Linux, 112 on Windows).</summary>
    public static bool IsOutOfSpace(IOException exception) =>
        (exception.HResult & 0xFFFF) is 28 or 122 or 112 || exception.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase);

    private string Folder(BackupId id) => Path.Combine(Root, id.ToString());

    private static string CheckedName(string fileName) =>
        fileName.Length > 0 && fileName.IndexOfAny(['/', '\\']) < 0 && fileName is not ("." or "..") ? fileName : throw new ArgumentException("A backup file name is one plain name.", nameof(fileName));

    private static void CreateFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, FolderMode);
            File.SetUnixFileMode(folder, FolderMode);
        }
    }

    private sealed class Writer(LocalTarget target, string folder) : IBackupWriter
    {
        public Task<ITargetFile> CreateFileAsync(string fileName, long expected, CancellationToken cancellationToken)
        {
            var path = Path.Combine(folder, CheckedName(fileName));
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = System.IO.FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous,
                    BufferSize = 1024 * 1024,
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = FileMode;
                }

                return Task.FromResult<ITargetFile>(new LocalFile(path, new FileStream(path + ".part", options)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw Translate(exception, "A backup file could not be created.");
            }
        }

        public async Task WriteManifestAsync(byte[] manifest, CancellationToken cancellationToken)
        {
            var file = await CreateFileAsync(BackupManifest.FileName, manifest.Length, cancellationToken).ConfigureAwait(false);
            await using (file.ConfigureAwait(false))
            {
                await file.Stream.WriteAsync(manifest, cancellationToken).ConfigureAwait(false);
                await file.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public Task AbortAsync(CancellationToken cancellationToken) => target.DeleteAsync(BackupId.Parse(Path.GetFileName(folder), null), cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class LocalFile(string path, FileStream stream) : ITargetFile
    {
        private bool _completed;

        public Stream Stream => stream;

        public async Task CompleteAsync(CancellationToken cancellationToken)
        {
            try
            {
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
                await stream.DisposeAsync().ConfigureAwait(false);
                File.Move(path + ".part", path, overwrite: false);
                _completed = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw Translate(exception, "A backup file could not be written.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            if (!_completed)
            {
                try
                {
                    File.Delete(path + ".part");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The run's abort deletes the folder.
                }
            }
        }
    }
}

/// <summary>The failure codes a target reports.</summary>
internal static class FailureReasonsLocal
{
    public const string Unavailable = Persistence.FailureReasons.TargetUnavailable;

    public const string Unwritable = Persistence.FailureReasons.TargetUnwritable;

    public const string OutOfSpace = Persistence.FailureReasons.OutOfSpace;
}
